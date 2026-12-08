using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq.Expressions;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Core.Types;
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

// ═════════════════════════════════════════════════════════════════════════════
// Part 1: 平台无关 DTO 与纯托管逻辑核（零 Win32 / Mono / Unity 专有依赖，便于未来安卓复用）
// ═════════════════════════════════════════════════════════════════════════════

internal sealed class AdvisorStateDto
{
    public bool HasActiveRun;
    public string RunId = string.Empty;
    public string Fingerprint = string.Empty;
    public int Day;
    public int Hour;
    public string RunState = string.Empty;
    public string Hero = string.Empty;
    public int PlayerHealth;
    public int TargetDummyHealth;
    public AdvisorBoardDto Board;
    public List<AdvisorMonsterDto> Monsters = new();
    public AdvisorStashDigestDto StashDigest;
    public List<AdvisorCandidateDto> Candidates = new();
}

internal sealed class AdvisorBoardDto
{
    public int Samples;
    public int DurationMs;
    public int StepMs = 500;
    public int KillTimeMs = -1;
    public float TotalDamage;
    public float TotalDefense;
    public float[] DirectDamageCurve = Array.Empty<float>();
    public float[] BurnDamageCurve = Array.Empty<float>();
    public float[] PoisonDamageCurve = Array.Empty<float>();
    public float[] TotalDamageCurve = Array.Empty<float>();
    public float[] ShieldCurve = Array.Empty<float>();
    public float[] HealthMaxGainCurve = Array.Empty<float>();
    public float[] EffectiveHealCurve = Array.Empty<float>();
    public float[] EffectiveRegenCurve = Array.Empty<float>();
    public float[] EffectiveLifestealCurve = Array.Empty<float>();
    public float[] TotalDefenseCurve = Array.Empty<float>();
    public AdvisorControlDto Control = new();
    public List<AdvisorCardStatDto> Cards = new();
    public List<AdvisorSynergyEdgeDto> SynergyEdges = new();
}

internal sealed class AdvisorControlDto
{
    public int SlowCount;
    public int SlowMs;
    public int FreezeCount;
    public int FreezeMs;
    public int FlyingChangeCount;
    public int DestroyCount;
}

internal sealed class AdvisorCardStatDto
{
    public string InstanceId = string.Empty;
    public string TemplateId = string.Empty;
    public string Name = string.Empty;
    public bool IsSkill;
    public int FirstCastMs = -1;
    public int CastCount;
    public float Damage;
    public float Defense;
    public string TooltipSummary = string.Empty;
}

internal sealed class AdvisorSynergyEdgeDto
{
    public string SourceId = string.Empty;
    public string SourceName = string.Empty;
    public string TargetId = string.Empty;
    public string TargetName = string.Empty;
    public string EffectType = string.Empty;
    public int Count;
    public float Value;
    public int DurationMs;
}

internal sealed class AdvisorMonsterDto
{
    public string EncounterInstanceId = string.Empty;
    public string TemplateId = string.Empty;
    public string Name = string.Empty;
    public int Samples;
    public int Wins;
    public int Losses;
    public int Draws;
    public double WinRate;
    public double AvgDurationMs;
    public double AvgPlayerHpRemaining;
    public bool Frozen;
}

internal sealed class AdvisorStashDigestDto
{
    public int StashCount;
    public List<AdvisorStashDigestItemDto> Items = new();
}

internal sealed class AdvisorStashDigestItemDto
{
    public string Category = string.Empty;
    public string InstanceId = string.Empty;
    public string Name = string.Empty;
    public string Badge = string.Empty;
    public bool Highlight;
    public string Detail = string.Empty;
}

internal sealed class AdvisorCandidateDto
{
    public string InstanceId = string.Empty;
    public string TemplateId = string.Empty;
    public string Name = string.Empty;
    public string CandidateType = string.Empty;
    public string Tier = string.Empty;
    public int Price;
    public string Enchantment = string.Empty;
}

internal sealed class AdvisorPreviewResponseDto
{
    public bool Ok;
    public string CandidateInstanceId = string.Empty;
    public string CandidateName = string.Empty;
    public string CandidateType = string.Empty;
    public string BaselineFingerprint = string.Empty;
    public int HorizonSec = 30;
    public float[] PreviewTotalDamageCurve = Array.Empty<float>();
    public float[] PreviewTotalDefenseCurve = Array.Empty<float>();
    public float DeltaDamage;
    public float DeltaDefense;
    public int DeltaKillTimeMs;
    public int BaselineKillTimeMs = -1;
    public int PreviewKillTimeMs = -1;
    public string Summary = string.Empty;
}

/// <summary>
/// 悬停预览 120ms 防抖与盘面指纹状态机（纯托管，零外部依赖）。
/// </summary>
internal sealed class HoverPreviewStateMachine
{
    internal const long DefaultDebounceMs = 120L;

    private readonly long _debounceMs;
    private string _hoveredInstanceId = string.Empty;
    private string _hoveredCandidateType = string.Empty;
    private string _hoveredTargetInstanceId = string.Empty;
    private int _hoveredTargetSocket = -1;
    private long _hoverStartMs;
    private string _dispatchedKey = string.Empty;
    private string _lastFingerprint = string.Empty;

    internal HoverPreviewStateMachine(long debounceMs = DefaultDebounceMs)
    {
        _debounceMs = debounceMs > 0 ? debounceMs : DefaultDebounceMs;
    }

    internal string HoveredInstanceId => _hoveredInstanceId;
    internal bool HasHover => !string.IsNullOrEmpty(_hoveredInstanceId);

    internal bool OnHoverEnter(
        string instanceId,
        string candidateType,
        string targetInstanceId,
        int targetSocket,
        long nowMs)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return Clear();
        }

        string normId = instanceId.Trim();
        string normType = candidateType ?? string.Empty;
        string normTarget = targetInstanceId ?? string.Empty;

        if (string.Equals(_hoveredInstanceId, normId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_hoveredCandidateType, normType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_hoveredTargetInstanceId, normTarget, StringComparison.OrdinalIgnoreCase)
            && _hoveredTargetSocket == targetSocket)
        {
            return false;
        }

        _hoveredInstanceId = normId;
        _hoveredCandidateType = normType;
        _hoveredTargetInstanceId = normTarget;
        _hoveredTargetSocket = targetSocket;
        _hoverStartMs = nowMs;
        _dispatchedKey = string.Empty;
        return true; // 切换了目标，调用方应取消旧请求并清理旧紫红预览
    }

    internal bool OnHoverExit(string instanceId)
    {
        if (string.IsNullOrEmpty(_hoveredInstanceId)) return false;
        if (!string.IsNullOrWhiteSpace(instanceId)
            && !string.Equals(_hoveredInstanceId, instanceId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Clear();
    }

    internal bool OnBoardFingerprintChanged(string fingerprint)
    {
        string next = fingerprint ?? string.Empty;
        if (string.Equals(_lastFingerprint, next, StringComparison.Ordinal)) return false;
        _lastFingerprint = next;
        _dispatchedKey = string.Empty;
        return true;
    }

    internal bool Clear()
    {
        bool hadAny = !string.IsNullOrEmpty(_hoveredInstanceId) || !string.IsNullOrEmpty(_dispatchedKey);
        _hoveredInstanceId = string.Empty;
        _hoveredCandidateType = string.Empty;
        _hoveredTargetInstanceId = string.Empty;
        _hoveredTargetSocket = -1;
        _hoverStartMs = 0L;
        _dispatchedKey = string.Empty;
        return hadAny;
    }

    internal bool PollShouldDispatch(
        long nowMs,
        int horizonSec,
        out string instanceId,
        out string candidateType,
        out string targetInstanceId,
        out int targetSocket)
    {
        instanceId = string.Empty;
        candidateType = string.Empty;
        targetInstanceId = string.Empty;
        targetSocket = -1;

        if (string.IsNullOrEmpty(_hoveredInstanceId)) return false;
        if (nowMs - _hoverStartMs < _debounceMs) return false;

        string key = $"{_hoveredInstanceId}|{_hoveredCandidateType}|{_hoveredTargetInstanceId}|{_hoveredTargetSocket}|{horizonSec}|{_lastFingerprint}";
        if (string.Equals(_dispatchedKey, key, StringComparison.Ordinal)) return false;

        _dispatchedKey = key;
        instanceId = _hoveredInstanceId;
        candidateType = _hoveredCandidateType;
        targetInstanceId = _hoveredTargetInstanceId;
        targetSocket = _hoveredTargetSocket;
        return true;
    }

    internal bool IsStillTargeting(string instanceId)
    {
        return !string.IsNullOrEmpty(_hoveredInstanceId)
            && string.Equals(_hoveredInstanceId, instanceId, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 平台无关的局内军师格式化、采样、JSON 反序列化与状态辅助纯算法类。
/// </summary>
internal static class AdvisorHudCore
{
    internal const int MaxMonsterSamples = 500;
    internal static readonly int[] WindowPresets = { 15, 30, 45, 60 };

    internal static int SanitizeWindowSeconds(int raw)
    {
        if (raw <= 0) return 30;
        if (raw < 1) return 1;
        if (raw > 60) return 60;
        return raw;
    }

    internal static float GetFontScale(int mode)
    {
        return mode switch
        {
            0 => 0.86f,
            2 => 1.16f,
            _ => 1.00f,
        };
    }

    /// <summary>野怪追加采样阶梯：50 → 100 → 200 → 500。</summary>
    internal static int GetNextMonsterSampleTier(int currentSamples)
    {
        if (currentSamples < 50) return 50;
        if (currentSamples < 100) return 100;
        if (currentSamples < 200) return 200;
        return MaxMonsterSamples;
    }

    /// <summary>兼容服务端 winRate 返回 0..1 小数或 0..100 百分数两种格式，统一换算为 0..100 百分比。</summary>
    internal static double NormalizeWinRatePercent(double rawWinRate, int wins, int samples)
    {
        if (double.IsNaN(rawWinRate) || double.IsInfinity(rawWinRate))
        {
            return samples > 0 ? Math.Max(0.0, Math.Min(100.0, wins * 100.0 / samples)) : 0.0;
        }

        if (rawWinRate > 1.0001)
        {
            return Math.Max(0.0, Math.Min(100.0, rawWinRate));
        }

        if (samples > 0)
        {
            double expectedPct = wins * 100.0 / samples;
            double asFractionPct = rawWinRate * 100.0;
            if (Math.Abs(asFractionPct - expectedPct) <= Math.Abs(rawWinRate - expectedPct))
            {
                return Math.Max(0.0, Math.Min(100.0, asFractionPct));
            }
            return Math.Max(0.0, Math.Min(100.0, rawWinRate));
        }

        return Math.Max(0.0, Math.Min(100.0, rawWinRate * 100.0));
    }

    internal static float SampleCurveAtSeconds(float[] curve, int stepMs, int horizonSec)
    {
        if (curve == null || curve.Length == 0) return 0f;
        int safeStep = stepMs > 0 ? stepMs : 500;
        int clampedSec = SanitizeWindowSeconds(horizonSec);
        int idx = (clampedSec * 1000) / safeStep - 1;
        if (idx < 0) idx = 0;
        if (idx >= curve.Length) idx = curve.Length - 1;
        float v = curve[idx];
        return (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) ? 0f : v;
    }

    internal static string FormatCompactNumber(float val)
    {
        if (float.IsNaN(val) || float.IsInfinity(val)) return "0";
        float abs = Math.Abs(val);
        string sign = val < 0f ? "-" : string.Empty;
        if (abs >= 100000f)
        {
            return sign + (abs / 1000f).ToString("0", CultureInfo.InvariantCulture) + "k";
        }
        if (abs >= 1000f)
        {
            return sign + (abs / 1000f).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        }
        return sign + Math.Round(abs).ToString("0", CultureInfo.InvariantCulture);
    }

    internal static string FormatSignedDelta(float delta)
    {
        if (Math.Abs(delta) < 0.5f) return "±0";
        string prefix = delta > 0f ? "+" : "-";
        return prefix + FormatCompactNumber(Math.Abs(delta));
    }

    internal static string FormatSecondsShort(double ms)
    {
        if (ms <= 0.0) return "—";
        double sec = ms / 1000.0;
        return sec.ToString(sec >= 10.0 ? "0.0" : "0.##", CultureInfo.InvariantCulture) + "s";
    }

    internal static string FormatSignedKillDelta(int deltaKillMs, int baselineKillMs, int previewKillMs)
    {
        if (baselineKillMs <= 0 && previewKillMs > 0)
        {
            return $"可斩({FormatSecondsShort(previewKillMs)})";
        }
        if (baselineKillMs > 0 && previewKillMs <= 0)
        {
            return "失斩";
        }
        if (Math.Abs(deltaKillMs) < 50)
        {
            return "斩杀持平";
        }
        double sec = deltaKillMs / 1000.0;
        string sign = sec > 0 ? "+" : "";
        return $"斩杀{sign}{sec.ToString("0.0", CultureInfo.InvariantCulture)}s";
    }

    internal static string FormatMonsterBadgeHeadline(AdvisorMonsterDto monster)
    {
        if (monster == null) return string.Empty;
        double pct = NormalizeWinRatePercent(monster.WinRate, monster.Wins, monster.Samples);
        string pctStr = Math.Round(pct).ToString("0", CultureInfo.InvariantCulture);
        string record = monster.Draws > 0
            ? $"{monster.Wins}:{monster.Losses}:{monster.Draws}"
            : $"{monster.Wins}:{monster.Losses}";
        return monster.Frozen
            ? $"{pctStr}% ({record}) [冻]"
            : $"{pctStr}% ({record})";
    }

    internal static string FormatMonsterBadgeSubline(AdvisorMonsterDto monster)
    {
        if (monster == null) return string.Empty;
        string avgSec = FormatSecondsShort(monster.AvgDurationMs);
        int hpRem = (int)Math.Round(Math.Max(0.0, monster.AvgPlayerHpRemaining));
        return hpRem > 0
            ? $"均时 {avgSec} · 余血 {hpRem} · {monster.Samples}场"
            : $"均时 {avgSec} · {monster.Samples}场";
    }

    internal static string FormatStashCategoryTag(string category)
    {
        if (string.IsNullOrWhiteSpace(category)) return "背包";
        string c = category.Trim().ToLowerInvariant();
        if (c.Contains("assembly") || c.Contains("disassemble") || c.Contains("拆")) return "装配";
        if (c.Contains("crypto") || c.Contains("coin") || c.Contains("币")) return "估值";
        if (c.Contains("quest") || c.Contains("hammer") || c.Contains("hold") || c.Contains("任务")) return "持有";
        if (c.Contains("parcel") || c.Contains("merchant") || c.Contains("包裹") || c.Contains("商")) return "包裹";
        if (c.Contains("util") || c.Contains("tool") || c.Contains("econ") || c.Contains("loot") || c.Contains("工具")) return "工具";
        return category.Length <= 4 ? category : category.Substring(0, 4);
    }

    internal static string FormatStashDigestLine(AdvisorStashDigestItemDto item)
    {
        if (item == null) return string.Empty;
        string tag = FormatStashCategoryTag(item.Category);
        var sb = new StringBuilder(64);
        sb.Append('[').Append(tag).Append("] ");
        if (!string.IsNullOrWhiteSpace(item.Name))
        {
            sb.Append(item.Name.Trim());
        }
        if (!string.IsNullOrWhiteSpace(item.Badge))
        {
            sb.Append(' ').Append(item.Badge.Trim());
        }
        if (!string.IsNullOrWhiteSpace(item.Detail))
        {
            sb.Append(" · ").Append(item.Detail.Trim());
        }
        return sb.ToString();
    }

    internal static string FormatControlStats(AdvisorControlDto ctrl)
    {
        if (ctrl == null) return "控制：减速 0 · 冰冻 0";
        var sb = new StringBuilder(96);
        sb.Append("控制：减速 ").Append(ctrl.SlowCount);
        if (ctrl.SlowMs > 0) sb.Append('(').Append(FormatSecondsShort(ctrl.SlowMs)).Append(')');
        sb.Append(" · 冰冻 ").Append(ctrl.FreezeCount);
        if (ctrl.FreezeMs > 0) sb.Append('(').Append(FormatSecondsShort(ctrl.FreezeMs)).Append(')');
        if (ctrl.FlyingChangeCount > 0) sb.Append(" · 飞行 ").Append(ctrl.FlyingChangeCount);
        if (ctrl.DestroyCount > 0) sb.Append(" · 摧毁 ").Append(ctrl.DestroyCount);
        return sb.ToString();
    }

    internal static string FormatEffectTypeZh(string effectType)
    {
        if (string.IsNullOrWhiteSpace(effectType)) return "联动";
        string k = effectType.Trim().ToLowerInvariant();
        if (k.Contains("charge")) return "充能";
        if (k.Contains("haste")) return "加速";
        if (k.Contains("slow")) return "减速";
        if (k.Contains("freeze")) return "冰冻";
        if (k.Contains("burn")) return "灼烧";
        if (k.Contains("poison")) return "剧毒";
        if (k.Contains("shield")) return "护盾";
        if (k.Contains("heal")) return "治疗";
        if (k.Contains("regen")) return "再生";
        if (k.Contains("crit")) return "暴击";
        if (k.Contains("ammo")) return "弹药";
        if (k.Contains("fly")) return "飞行";
        if (k.Contains("destroy")) return "摧毁";
        if (k.Contains("damage")) return "伤害";
        return effectType;
    }

    /// <summary>
    /// 零额外模拟，直接从缓存的 AdvisorBoardDto 为己方场上物品/技能生成 1-2 行 0-X 秒实战触发链摘要。
    /// </summary>
    internal static string BuildTooltipTriggerSummary(
        AdvisorBoardDto board,
        string instanceId,
        string templateId,
        int windowSec)
    {
        if (board == null || board.Cards == null || board.Cards.Count == 0) return string.Empty;

        AdvisorCardStatDto matched = null;
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            for (int i = 0; i < board.Cards.Count; i++)
            {
                var c = board.Cards[i];
                if (c != null && string.Equals(c.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
                {
                    matched = c;
                    break;
                }
            }
        }

        if (matched == null && !string.IsNullOrWhiteSpace(templateId))
        {
            int hits = 0;
            AdvisorCardStatDto candidate = null;
            for (int i = 0; i < board.Cards.Count; i++)
            {
                var c = board.Cards[i];
                if (c != null && string.Equals(c.TemplateId, templateId, StringComparison.OrdinalIgnoreCase))
                {
                    hits++;
                    candidate = c;
                }
            }
            if (hits == 1) matched = candidate;
        }

        if (matched == null) return string.Empty;

        int safeWin = SanitizeWindowSeconds(windowSec);
        if (!string.IsNullOrWhiteSpace(matched.TooltipSummary))
        {
            string raw = matched.TooltipSummary.Trim().TrimStart('⚔', ' ');
            if (raw.StartsWith("军师", StringComparison.Ordinal))
            {
                return raw;
            }
            return $"军师 0-{safeWin}s：{raw}";
        }

        var sb = new StringBuilder(140);
        sb.Append("军师 0-").Append(safeWin).Append("s：");
        if (matched.FirstCastMs >= 0)
        {
            sb.Append("首动 ").Append(FormatSecondsShort(matched.FirstCastMs)).Append(" · ");
        }
        sb.Append("发动 ").Append(matched.CastCount).Append("次");
        if (matched.Damage > 0.5f)
        {
            sb.Append(" · 伤 ").Append(FormatCompactNumber(matched.Damage));
        }
        if (matched.Defense > 0.5f)
        {
            sb.Append(" · 防 ").Append(FormatCompactNumber(matched.Defense));
        }

        // 筛选该卡主导的前 3 条因果联动边
        if (board.SynergyEdges != null && board.SynergyEdges.Count > 0)
        {
            string cardId = matched.InstanceId;
            AdvisorSynergyEdgeDto top1 = null, top2 = null, top3 = null;
            for (int i = 0; i < board.SynergyEdges.Count; i++)
            {
                var e = board.SynergyEdges[i];
                if (e == null || string.IsNullOrEmpty(cardId)) continue;
                bool isSrc = string.Equals(e.SourceId, cardId, StringComparison.OrdinalIgnoreCase);
                bool isDst = string.Equals(e.TargetId, cardId, StringComparison.OrdinalIgnoreCase);
                if (!isSrc && !isDst) continue;

                int score = e.Count * 100 + (int)e.Value + (e.DurationMs / 100);
                if (top1 == null || score > EdgeScore(top1))
                {
                    top3 = top2;
                    top2 = top1;
                    top1 = e;
                }
                else if (top2 == null || score > EdgeScore(top2))
                {
                    top3 = top2;
                    top2 = e;
                }
                else if (top3 == null || score > EdgeScore(top3))
                {
                    top3 = e;
                }
            }

            if (top1 != null)
            {
                sb.Append('\n').Append("联动：");
                AppendEdgeSnippet(sb, top1, cardId);
                if (top2 != null)
                {
                    sb.Append(" · ");
                    AppendEdgeSnippet(sb, top2, cardId);
                }
                if (top3 != null)
                {
                    sb.Append(" · ");
                    AppendEdgeSnippet(sb, top3, cardId);
                }
            }
        }

        return sb.ToString();
    }

    private static int EdgeScore(AdvisorSynergyEdgeDto e)
        => e == null ? 0 : (e.Count * 100 + (int)e.Value + (e.DurationMs / 100));

    private static void AppendEdgeSnippet(StringBuilder sb, AdvisorSynergyEdgeDto e, string selfId)
    {
        bool outgoing = string.Equals(e.SourceId, selfId, StringComparison.OrdinalIgnoreCase);
        string eff = FormatEffectTypeZh(e.EffectType);
        string peer = outgoing
            ? (!string.IsNullOrWhiteSpace(e.TargetName) ? e.TargetName : "目标")
            : (!string.IsNullOrWhiteSpace(e.SourceName) ? e.SourceName : "来源");
        if (peer.Length > 8) peer = peer.Substring(0, 8) + "...";

        sb.Append(outgoing ? eff + "->" + peer : peer + "->" + eff);
        if (e.Count > 1) sb.Append("x").Append(e.Count);
        else if (e.DurationMs > 0) sb.Append('(').Append(FormatSecondsShort(e.DurationMs)).Append(')');
        else if (e.Value >= 1f) sb.Append('(').Append(FormatCompactNumber(e.Value)).Append(')');
    }

    internal static AdvisorStateDto ParseStateJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var root = JObject.Parse(json);
            var dto = new AdvisorStateDto
            {
                HasActiveRun = ReadBool(root, "hasActiveRun", "HasActiveRun"),
                RunId = ReadStr(root, "runId", "RunId"),
                Fingerprint = ReadStr(root, "fingerprint", "Fingerprint"),
                Day = ReadInt(root, "day", "Day"),
                Hour = ReadInt(root, "hour", "Hour"),
                RunState = ReadStr(root, "runState", "RunState"),
                Hero = ReadStr(root, "hero", "Hero"),
                PlayerHealth = ReadInt(root, "playerHealth", "PlayerHealth"),
                TargetDummyHealth = ReadInt(root, "targetDummyHealth", "TargetDummyHealth"),
            };

            if ((root["board"] ?? root["Board"]) is JObject bObj)
            {
                dto.Board = ParseBoardObject(bObj);
            }

            if ((root["monsters"] ?? root["Monsters"]) is JArray mArr)
            {
                for (int i = 0; i < mArr.Count; i++)
                {
                    if (mArr[i] is JObject mObj)
                    {
                        dto.Monsters.Add(ParseMonsterObject(mObj));
                    }
                }
            }

            if ((root["stashDigest"] ?? root["StashDigest"]) is JObject sObj)
            {
                var sd = new AdvisorStashDigestDto
                {
                    StashCount = ReadInt(sObj, "stashCount", "StashCount"),
                };
                if ((sObj["items"] ?? sObj["Items"]) is JArray siArr)
                {
                    for (int i = 0; i < siArr.Count; i++)
                    {
                        if (siArr[i] is not JObject it) continue;
                        sd.Items.Add(new AdvisorStashDigestItemDto
                        {
                            Category = ReadStr(it, "category", "Category"),
                            InstanceId = ReadStr(it, "instanceId", "InstanceId"),
                            Name = ReadStr(it, "name", "Name"),
                            Badge = ReadStr(it, "badge", "Badge"),
                            Highlight = ReadBool(it, "highlight", "Highlight"),
                            Detail = ReadStr(it, "detail", "Detail"),
                        });
                    }
                }
                dto.StashDigest = sd;
            }

            if ((root["candidates"] ?? root["Candidates"]) is JArray cArr)
            {
                for (int i = 0; i < cArr.Count; i++)
                {
                    if (cArr[i] is not JObject cObj) continue;
                    dto.Candidates.Add(new AdvisorCandidateDto
                    {
                        InstanceId = ReadStr(cObj, "instanceId", "InstanceId"),
                        TemplateId = ReadStr(cObj, "templateId", "TemplateId"),
                        Name = ReadStr(cObj, "name", "Name"),
                        CandidateType = ReadStr(cObj, "candidateType", "CandidateType"),
                        Tier = ReadStr(cObj, "tier", "Tier"),
                        Price = ReadInt(cObj, "price", "Price"),
                        Enchantment = ReadStr(cObj, "enchantment", "Enchantment"),
                    });
                }
            }

            return dto;
        }
        catch
        {
            return null;
        }
    }

    internal static AdvisorMonsterDto ParseMonsterMoreJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var root = JObject.Parse(json);
            if (!ReadBool(root, "ok", "Ok", defaultVal: true)) return null;
            if ((root["monster"] ?? root["Monster"]) is JObject mObj)
            {
                return ParseMonsterObject(mObj);
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    internal static AdvisorPreviewResponseDto ParsePreviewJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var root = JObject.Parse(json);
            return new AdvisorPreviewResponseDto
            {
                Ok = ReadBool(root, "ok", "Ok"),
                CandidateInstanceId = ReadStr(root, "candidateInstanceId", "CandidateInstanceId"),
                CandidateName = ReadStr(root, "candidateName", "CandidateName"),
                CandidateType = ReadStr(root, "candidateType", "CandidateType"),
                BaselineFingerprint = ReadStr(root, "baselineFingerprint", "BaselineFingerprint"),
                HorizonSec = ReadInt(root, "horizonSec", "HorizonSec", 30),
                PreviewTotalDamageCurve = ReadFloatArray(root, "previewTotalDamageCurve", "PreviewTotalDamageCurve"),
                PreviewTotalDefenseCurve = ReadFloatArray(root, "previewTotalDefenseCurve", "PreviewTotalDefenseCurve"),
                DeltaDamage = ReadFloat(root, "deltaDamage", "DeltaDamage"),
                DeltaDefense = ReadFloat(root, "deltaDefense", "DeltaDefense"),
                DeltaKillTimeMs = ReadInt(root, "deltaKillTimeMs", "DeltaKillTimeMs"),
                BaselineKillTimeMs = ReadInt(root, "baselineKillTimeMs", "BaselineKillTimeMs", -1),
                PreviewKillTimeMs = ReadInt(root, "previewKillTimeMs", "PreviewKillTimeMs", -1),
                Summary = ReadStr(root, "summary", "Summary"),
            };
        }
        catch
        {
            return null;
        }
    }

    private static AdvisorBoardDto ParseBoardObject(JObject bObj)
    {
        var board = new AdvisorBoardDto
        {
            Samples = ReadInt(bObj, "samples", "Samples"),
            DurationMs = ReadInt(bObj, "durationMs", "DurationMs"),
            StepMs = ReadInt(bObj, "stepMs", "StepMs", 500),
            KillTimeMs = ReadInt(bObj, "killTimeMs", "KillTimeMs", -1),
            TotalDamage = ReadFloat(bObj, "totalDamage", "TotalDamage"),
            TotalDefense = ReadFloat(bObj, "totalDefense", "TotalDefense"),
            DirectDamageCurve = ReadFloatArray(bObj, "directDamageCurve", "DirectDamageCurve"),
            BurnDamageCurve = ReadFloatArray(bObj, "burnDamageCurve", "BurnDamageCurve"),
            PoisonDamageCurve = ReadFloatArray(bObj, "poisonDamageCurve", "PoisonDamageCurve"),
            TotalDamageCurve = ReadFloatArray(bObj, "totalDamageCurve", "TotalDamageCurve"),
            ShieldCurve = ReadFloatArray(bObj, "shieldCurve", "ShieldCurve"),
            HealthMaxGainCurve = ReadFloatArray(bObj, "healthMaxGainCurve", "HealthMaxGainCurve"),
            EffectiveHealCurve = ReadFloatArray(bObj, "effectiveHealCurve", "EffectiveHealCurve"),
            EffectiveRegenCurve = ReadFloatArray(bObj, "effectiveRegenCurve", "EffectiveRegenCurve"),
            EffectiveLifestealCurve = ReadFloatArray(bObj, "effectiveLifestealCurve", "EffectiveLifestealCurve"),
            TotalDefenseCurve = ReadFloatArray(bObj, "totalDefenseCurve", "TotalDefenseCurve"),
        };

        if ((bObj["control"] ?? bObj["Control"]) is JObject ctrlObj)
        {
            board.Control = new AdvisorControlDto
            {
                SlowCount = ReadInt(ctrlObj, "slowCount", "SlowCount"),
                SlowMs = ReadInt(ctrlObj, "slowMs", "SlowMs"),
                FreezeCount = ReadInt(ctrlObj, "freezeCount", "FreezeCount"),
                FreezeMs = ReadInt(ctrlObj, "freezeMs", "FreezeMs"),
                FlyingChangeCount = ReadInt(ctrlObj, "flyingChangeCount", "FlyingChangeCount"),
                DestroyCount = ReadInt(ctrlObj, "destroyCount", "DestroyCount"),
            };
        }

        if ((bObj["cards"] ?? bObj["Cards"]) is JArray cardsArr)
        {
            for (int i = 0; i < cardsArr.Count; i++)
            {
                if (cardsArr[i] is not JObject cObj) continue;
                board.Cards.Add(new AdvisorCardStatDto
                {
                    InstanceId = ReadStr(cObj, "instanceId", "InstanceId"),
                    TemplateId = ReadStr(cObj, "templateId", "TemplateId"),
                    Name = ReadStr(cObj, "name", "Name"),
                    IsSkill = ReadBool(cObj, "isSkill", "IsSkill"),
                    FirstCastMs = ReadInt(cObj, "firstCastMs", "FirstCastMs", -1),
                    CastCount = ReadInt(cObj, "castCount", "CastCount"),
                    Damage = ReadFloat(cObj, "damage", "Damage"),
                    Defense = ReadFloat(cObj, "defense", "Defense"),
                    TooltipSummary = ReadStr(cObj, "tooltipSummary", "TooltipSummary"),
                });
            }
        }

        if ((bObj["synergyEdges"] ?? bObj["SynergyEdges"]) is JArray edgeArr)
        {
            for (int i = 0; i < edgeArr.Count; i++)
            {
                if (edgeArr[i] is not JObject eObj) continue;
                board.SynergyEdges.Add(new AdvisorSynergyEdgeDto
                {
                    SourceId = ReadStr(eObj, "sourceId", "SourceId"),
                    SourceName = ReadStr(eObj, "sourceName", "SourceName"),
                    TargetId = ReadStr(eObj, "targetId", "TargetId"),
                    TargetName = ReadStr(eObj, "targetName", "TargetName"),
                    EffectType = ReadStr(eObj, "effectType", "EffectType"),
                    Count = ReadInt(eObj, "count", "Count"),
                    Value = ReadFloat(eObj, "value", "Value"),
                    DurationMs = ReadInt(eObj, "durationMs", "DurationMs"),
                });
            }
        }

        return board;
    }

    private static AdvisorMonsterDto ParseMonsterObject(JObject mObj)
    {
        return new AdvisorMonsterDto
        {
            EncounterInstanceId = ReadStr(mObj, "encounterInstanceId", "EncounterInstanceId"),
            TemplateId = ReadStr(mObj, "templateId", "TemplateId"),
            Name = ReadStr(mObj, "name", "Name"),
            Samples = ReadInt(mObj, "samples", "Samples"),
            Wins = ReadInt(mObj, "wins", "Wins"),
            Losses = ReadInt(mObj, "losses", "Losses"),
            Draws = ReadInt(mObj, "draws", "Draws"),
            WinRate = ReadDouble(mObj, "winRate", "WinRate"),
            AvgDurationMs = ReadDouble(mObj, "avgDurationMs", "AvgDurationMs"),
            AvgPlayerHpRemaining = ReadDouble(mObj, "avgPlayerHpRemaining", "AvgPlayerHpRemaining"),
            Frozen = ReadBool(mObj, "frozen", "Frozen"),
        };
    }

    private static string ReadStr(JObject o, string k1, string k2)
        => (string)(o[k1] ?? o[k2]) ?? string.Empty;

    private static bool ReadBool(JObject o, string k1, string k2, bool defaultVal = false)
    {
        var tok = o[k1] ?? o[k2];
        if (tok == null || tok.Type == JTokenType.Null) return defaultVal;
        try { return tok.Value<bool>(); } catch { return defaultVal; }
    }

    private static int ReadInt(JObject o, string k1, string k2, int defaultVal = 0)
    {
        var tok = o[k1] ?? o[k2];
        if (tok == null || tok.Type == JTokenType.Null) return defaultVal;
        try { return tok.Value<int>(); } catch { return defaultVal; }
    }

    private static float ReadFloat(JObject o, string k1, string k2, float defaultVal = 0f)
    {
        var tok = o[k1] ?? o[k2];
        if (tok == null || tok.Type == JTokenType.Null) return defaultVal;
        try { return tok.Value<float>(); } catch { return defaultVal; }
    }

    private static double ReadDouble(JObject o, string k1, string k2, double defaultVal = 0.0)
    {
        var tok = o[k1] ?? o[k2];
        if (tok == null || tok.Type == JTokenType.Null) return defaultVal;
        try { return tok.Value<double>(); } catch { return defaultVal; }
    }

    private static float[] ReadFloatArray(JObject o, string k1, string k2)
    {
        if ((o[k1] ?? o[k2]) is not JArray arr || arr.Count == 0) return Array.Empty<float>();
        int n = arr.Count > VectorCurveMath.MaxBuckets ? VectorCurveMath.MaxBuckets : arr.Count;
        var res = new float[n];
        for (int i = 0; i < n; i++)
        {
            try { res[i] = arr[i]?.Value<float>() ?? 0f; }
            catch { res[i] = 0f; }
        }
        return res;
    }
}

// ═════════════════════════════════════════════════════════════════════════════
// Part 2: PC 端局内军师 HUD 模块（崩溃隔离沙箱 + 原生 uGUI + 零卡顿 SSE/预览）
// ═════════════════════════════════════════════════════════════════════════════

/// <summary>
/// 局内军师 HUD 模块（严格遵循 ModuleHost 沙箱、NativeUguiFactory 巴扎暗金视觉与 compat_doctor.py Stage 4 0 告警铁律）：
///   ① 野怪三选一战前胜率徽标（追踪 EncounterController，+ 追加采样 50→100→200→500，开背包隐藏，战后冻结）；
///   ② 背包关闭实时摘要 HUD（追踪 BoardManager.playerStashAnchor，拆解/估值/持有任务/包裹商人高亮）；
///   ③ 左侧默认折叠暗金实时伤害/防御曲线面板（VectorCurveGraphic 零 GC，F6 快捷键，透明度/字号/Log/堆叠/基准线/斩杀线）；
///   ④ 悬停第 4 条亮紫红预览曲线（120ms 防抖 + 划走即取消，折叠态在耳标旁弹轻量差值条）；
///   ⑤ 原生 CardTooltipController 底部 0-X 秒实战触发链子行（零额外算力，绝不破坏原版关键词链接索引）。
/// </summary>
internal sealed class CombatAdvisorHudModule : IBuiltInPatchModule
{
    internal static CombatAdvisorHudModule Instance { get; private set; }

    public ModManifest Manifest { get; } = new ModManifest
    {
        Id = "bazaar.gameplay.advisor_hud",
        Name = "局内军师 HUD（野怪胜率/背包摘要/曲线与触发链）",
        Version = "2.1.0",
        Author = "BazaarModKit",
        Description = "野怪三选一战前胜率徽标、背包关闭实时摘要、零分配暗金伤害/防御曲线、悬停第 4 紫红预览曲线与原生 Tooltip 0-X 秒触发链。",
        IsBuiltIn = true,
        DefaultEnabled = true,
        Category = "Gameplay",
        SupportsHotReload = true,
    };

    public SafeHarmonyPatcher Patcher { get; private set; }
    internal IModContext Context => _ctx;

    private IModContext _ctx;
    private volatile bool _moduleActive;

    // ── 异步生命周期与取消令牌（OnDisable 彻底取消）──────────────────────────
    private CancellationTokenSource _moduleCts;
    private CancellationTokenSource _sseCts;
    private CancellationTokenSource _previewCts;
    private readonly object _asyncLock = new();
    private int _previewRequestSeq;
    private int _pollInFlight;
    private volatile bool _sseConnected;
    private long _lastStateReceivedMs;
    private long _lastFallbackPollMs;
    private long _lastContextRefreshMs;
    private int _lastAuthGeneration = -1;
    private string _lastServerBaseRaw;
    private string _lastServerBase = string.Empty;

    // ── 数据状态缓存 ──────────────────────────────────────────────────────────
    private volatile AdvisorStateDto _latestState;
    private volatile AdvisorPreviewResponseDto _activePreview;
    private volatile bool _stateDirty;
    private volatile bool _previewDirty;
    private readonly HashSet<string> _monsterMoreInFlight = new(StringComparer.OrdinalIgnoreCase);
    private volatile int _monsterMoreInFlightCount;
    private readonly HoverPreviewStateMachine _hoverSm = new(HoverPreviewStateMachine.DefaultDebounceMs);

    // ── 实时场景/配置监测状态 ─────────────────────────────────────────────────
    private bool _wasInRun;
    private bool _cachedInRunState;
    private float _nextInRunProbeTime;
    private bool _lastStorageOpen;
    private bool _lastInCombat;
    private bool _lastInPostCombat;
    private object _lastObservedStateObj;
    private int _lastObservedStateNameInt = int.MinValue;
    private float _nextLocalStateProbeTime;
    private int _appliedConfigVersion = -1;
    private float _nextFontCheckTime;
    private float _nextAnchorScanTime;
    private bool _curvePanelExpanded; // 默认贴左侧紧凑折叠，绝不遮挡棋盘
    private bool _hasStashAnchoredPos;
    private Vector2 _lastStashAnchoredPos;
    private const float AnchoredPosDiffThresholdSqr = 0.25f; // 0.5px 阈值 Diff，避免每帧无意义标脏 UGUI Canvas

    // ── 面板内曲线可调选项（热同步 ConfigEntry）───────────────────────────────
    private CurveChartMode _chartMode = CurveChartMode.Combined;
    private bool _stackedAreaMode;
    private bool _showBaseline = true;
    private bool _showKillLine = true;

    // ── 反射成员句柄（严格按 docs/recon/src_runtime/ 真实签名，每类型独立变量名）─
    private static bool _reflectResolved;

    private static PropertyInfo _dataCurrentStateProp;
    private static PropertyInfo _dataIsStorageOpenProp;
    private static PropertyInfo _dataIsInCombatProp;
    private static PropertyInfo _dataIsInPostCombatProp;
    private static PropertyInfo _dataCardAndSkillLookupProp;
    private static PropertyInfo _dataCardCtrlToBoardTargetProp;
    private static PropertyInfo _dataCurrentEncounterCtrlProp;

    private static PropertyInfo _cardCtrlCardDataProp;
    private static PropertyInfo _cardCtrlAnyDraggingProp;

    private static Type _encounterCtrlType;
    private static FieldInfo _encounterPortraitField;

    private static PropertyInfo _boardMgrInstanceProp;
    private static PropertyInfo _boardMgrStorageMovingProp;
    private static FieldInfo _boardMgrPlayerStashAnchorField;

    private static PropertyInfo _lookupCardCtrlDictProp;

    private static PropertyInfo _tooltipCurrentCardProp;
    private static PropertyInfo _tooltipCanvasContentRtProp;
    private static FieldInfo _tooltipCurrentCardField;
    private static FieldInfo _tooltipActiveParentField;
    private static FieldInfo _tooltipPassiveParentField;

    private static PropertyInfo _skillProxyCardProp;

    // ── 热路径零装箱编译委托（避免每帧 PropertyInfo.GetValue 装箱 bool / 拼串）──
    private static Func<object> _getDataCurrentState;
    private static Func<bool> _getDataIsStorageOpen;
    private static Func<bool> _getDataIsInCombat;
    private static Func<bool> _getDataIsInPostCombat;
    private static Func<bool> _getCardAnyDragging;
    private static Func<object> _getBoardMgrInstance;
    private static Func<object, bool> _getBoardMgrStorageMoving;
    private static Func<object, Transform> _getBoardMgrPlayerStashAnchor;
    private static Type _cachedStateNameOwnerType;
    private static Func<object, int> _getStateNameInt;

    // ── 新旧双输入系统热键（F6 / F7 / Tab）────────────────────────────────────
    private static bool _inputChecked;
    private static bool _legacyInputDisabled;
    private static string _cachedHotkeyRaw;
    private static int _cachedHotkeyMode = 1; // 0=None, 1=F6, 2=F7, 3=Tab
    private static Func<object> _getKbCurrent;
    private static Func<object, object> _getF6Key;
    private static Func<object, object> _getF7Key;
    private static Func<object, object> _getTabKey;
    private static Func<object, bool> _getKeyPressedThisFrame;

    // ── uGUI 资产与控件句柄 ───────────────────────────────────────────────────
    private readonly NativeUguiFactory _ui = new();
    private GameObject _tickerGo;
    private GameObject _uiRootGo;
    private Canvas _hudCanvas;
    private RectTransform _canvasRt;
    private Camera _cachedMainCam;

    // 1. 野怪胜率徽标池（最多 4 个，零 GC 复用）
    private const int MonsterBadgePoolSize = 4;
    private readonly MonsterBadgeView[] _monsterBadges = new MonsterBadgeView[MonsterBadgePoolSize];
    private readonly List<EncounterAnchorEntry> _encounterAnchorScratch = new(8);
    private readonly HashSet<int> _encounterSeenScratch = new();

    // 2. 背包关闭摘要 HUD
    private const int StashDigestMaxRows = 6;
    private GameObject _stashDigestGo;
    private RectTransform _stashDigestRt;
    private Image _stashDigestBg;
    private TextMeshProUGUI _stashDigestTitleText;
    private readonly StashDigestRowView[] _stashDigestRows = new StashDigestRowView[StashDigestMaxRows];

    // 3. 左侧暗金曲线面板（折叠耳标 + 折叠态悬停差值条 + 展开态主卡片）
    private GameObject _collapsedEarGo;
    private RectTransform _collapsedEarRt;
    private Image _collapsedEarBg;
    private TextMeshProUGUI _collapsedEarTitleText;
    private TextMeshProUGUI _collapsedEarSubText;
    private Image _collapsedEarDot;

    private GameObject _collapsedPreviewStripGo;
    private RectTransform _collapsedPreviewStripRt;
    private TextMeshProUGUI _collapsedPreviewStripText;

    private GameObject _curvePanelGo;
    private RectTransform _curvePanelRt;
    private Image _curvePanelBg;
    private Image _curveSseDot;
    private TextMeshProUGUI _curveHeaderTitleText;
    private TextMeshProUGUI _curveHeaderMetaText;
    private TextMeshProUGUI _curveKpiDmgText;
    private TextMeshProUGUI _curveKpiDefText;
    private TextMeshProUGUI _curveKpiKillText;
    private TextMeshProUGUI _curveKpiTargetText;
    private VectorCurveGraphic _curveGraphic;
    private TextMeshProUGUI _axisYTopText;
    private TextMeshProUGUI _axisYMidText;
    private TextMeshProUGUI _axisXMidText;
    private TextMeshProUGUI _axisXMaxText;
    private TextMeshProUGUI _curveLegendText;
    private GameObject _previewBannerGo;
    private TextMeshProUGUI _previewBannerTitleText;
    private TextMeshProUGUI _previewBannerDetailText;
    private TextMeshProUGUI _controlStatsText;

    private readonly NativeUguiFactory.ButtonHandle[] _modeChipBtns = new NativeUguiFactory.ButtonHandle[3];
    private readonly NativeUguiFactory.ButtonHandle[] _windowChipBtns = new NativeUguiFactory.ButtonHandle[4];
    private NativeUguiFactory.ButtonHandle _chipStackedBtn;
    private NativeUguiFactory.ButtonHandle _chipLogBtn;
    private NativeUguiFactory.ButtonHandle _chipBaselineBtn;
    private NativeUguiFactory.ButtonHandle _chipKillLineBtn;

    // 5. 原生 Tooltip 底部挂载行追踪（OnDisable 彻底销毁）
    private static int _inTooltipResetDepth;
    private const string TooltipFooterName = "BazaarAdvisorTooltipFooter";
    private readonly Dictionary<int, TooltipFooterEntry> _tooltipFooters = new();

    // ── 内部视图结构 ──────────────────────────────────────────────────────────

    private sealed class MonsterBadgeView
    {
        public GameObject Root;
        public RectTransform Rect;
        public Image Bg;
        public Image Border;
        public TextMeshProUGUI HeadlineText;
        public TextMeshProUGUI SublineText;
        public NativeUguiFactory.ButtonHandle MoreBtn;
        public string BoundInstanceId = string.Empty;
        public int BoundSamples;
        public bool BoundFrozen;
        public bool HasAnchoredPos;
        public Vector2 LastAnchoredPos;
        public bool HasRenderedOnce;
        public string LastRenderedInstanceId = string.Empty;
        public int LastRenderedSamples;
        public int LastRenderedWins;
        public int LastRenderedLosses;
        public int LastRenderedDraws;
        public bool LastRenderedFrozen;
        public bool LastRenderedBusy;
    }

    private struct EncounterAnchorEntry
    {
        public Component Controller;
        public string InstanceId;
        public string TemplateId;
        public Vector3 WorldAnchor;
    }

    private sealed class StashDigestRowView
    {
        public GameObject Root;
        public Image Bg;
        public Image Border;
        public TextMeshProUGUI Text;
    }

    private sealed class TooltipFooterEntry
    {
        public GameObject Root;
        public RectTransform BoxRect;
        public TextMeshProUGUI Text;
        public RectTransform LayoutParent;
    }

    private sealed class AdvisorHudTicker : MonoBehaviour
    {
        internal CombatAdvisorHudModule Owner;
        private ModuleHost _boundHost;
        private CombatAdvisorHudModule _boundOwner;
        private ModuleHost.GuardedInvoker _tickInvoker;

        private void Update()
        {
            var owner = Owner;
            if (owner == null) return;
            var host = BazaarLauncherPlugin.Host;
            if (host != null)
            {
                if (_tickInvoker == null || !ReferenceEquals(_boundHost, host) || !ReferenceEquals(_boundOwner, owner))
                {
                    _boundHost = host;
                    _boundOwner = owner;
                    _tickInvoker = host.CreateGuardedInvoker(owner.Manifest.Id, "Tick", owner.OnMainThreadTick);
                }
                _tickInvoker.Invoke();
            }
            else
            {
                try { owner.OnMainThreadTick(); }
                catch (Exception ex) { DiagLog.SwallowOnce("AdvisorHudTicker.Update", ex); }
            }
        }
    }

    /// <summary>通用二维安全区拖拽组件（支持将自定义偏移持久化至 ConfigEntry）。</summary>
    private sealed class HudFreeDragBehavior : MonoBehaviour, IBeginDragHandler, IDragHandler, IEndDragHandler
    {
        private Vector2 _startPointer;
        private Vector2 _startOffset;
        private bool _dragging;
        internal float LastDragEndTime = -10f;
        internal Func<Vector2> GetCurrentOffset;
        internal Action<Vector2, bool> OnOffsetChanged;
        internal float ClampX = 760f;
        internal float ClampY = 420f;

        internal bool WasRecentlyDragged() => _dragging || (Time.unscaledTime - LastDragEndTime) < 0.16f;

        public void OnBeginDrag(PointerEventData eventData)
        {
            if (eventData == null || eventData.button != PointerEventData.InputButton.Left) return;
            _startPointer = eventData.position;
            _startOffset = GetCurrentOffset != null ? GetCurrentOffset() : Vector2.zero;
            _dragging = false;
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (eventData == null) return;
            Vector2 deltaScreen = eventData.position - _startPointer;
            if (!_dragging && deltaScreen.sqrMagnitude < 36f) return;
            _dragging = true;
            Vector2 next = ComputeClamped(deltaScreen);
            OnOffsetChanged?.Invoke(next, false);
        }

        public void OnEndDrag(PointerEventData eventData)
        {
            if (!_dragging) return;
            _dragging = false;
            LastDragEndTime = Time.unscaledTime;
            Vector2 deltaScreen = eventData != null ? (eventData.position - _startPointer) : Vector2.zero;
            Vector2 final = ComputeClamped(deltaScreen);
            OnOffsetChanged?.Invoke(final, true);
        }

        private Vector2 ComputeClamped(Vector2 deltaScreen)
        {
            var canvas = GetComponentInParent<Canvas>();
            float scale = canvas != null && canvas.scaleFactor > 0.01f ? canvas.scaleFactor : 1f;
            float nx = Mathf.Clamp(_startOffset.x + deltaScreen.x / scale, -ClampX, ClampX);
            float ny = Mathf.Clamp(_startOffset.y + deltaScreen.y / scale, -ClampY, ClampY);
            return new Vector2(nx, ny);
        }
    }

    // ── 模块生命周期（IBuiltInPatchModule）──────────────────────────────────

    public void OnLoad(IModContext context)
    {
        _ctx = context;
        Instance = this;
        ResolveReflectionHandles();
    }

    public void OnEnable()
    {
        _moduleActive = true;
        ResolveReflectionHandles();

        lock (_asyncLock)
        {
            CancelAndDisposeCts(ref _moduleCts);
            _moduleCts = HttpClientHub.CreateLinkedCts();
        }

        Patcher = new SafeHarmonyPatcher(Manifest.Id);
        InstallAllPatches(Patcher);

        SceneManager.activeSceneChanged += OnActiveSceneChanged;

        MainThreadDispatcher.Enqueue(() =>
        {
            if (!_moduleActive) return;
            EnsureTickerAndUiInstalled();
            ApplyConfigToUi(force: true);
        });

        BazaarLauncherPlugin.Log?.LogInfo(
            $"[CombatAdvisorHud] 局内军师 HUD 模块已启用 ({Patcher.FormatSummary(includeReasons: false)})");
    }

    public void OnDisable()
    {
        _moduleActive = false;
        SceneManager.activeSceneChanged -= OnActiveSceneChanged;

        StopAllAsyncWork();
        Patcher?.UnpatchAll();

        _latestState = null;
        _activePreview = null;
        _hoverSm.Clear();
        _wasInRun = false;

        MainThreadDispatcher.Enqueue(DestroyAllUiAndInjectedFooters);
    }

    public void OnUnload()
    {
        OnDisable();
        if (Instance == this) Instance = null;
    }

    private void OnActiveSceneChanged(Scene prev, Scene next)
    {
        _cachedMainCam = null;
        _nextInRunProbeTime = 0f;
        _nextLocalStateProbeTime = 0f;
        _lastObservedStateObj = null;
        _lastObservedStateNameInt = int.MinValue;
        _hasStashAnchoredPos = false;
        CancelPreviewRequestAndClear();
        _hoverSm.Clear();
    }

    private void StopAllAsyncWork()
    {
        lock (_asyncLock)
        {
            CancelAndDisposeCts(ref _previewCts);
            CancelAndDisposeCts(ref _sseCts);
            CancelAndDisposeCts(ref _moduleCts);
            _monsterMoreInFlight.Clear();
            _monsterMoreInFlightCount = 0;
        }
        _sseConnected = false;
        Interlocked.Exchange(ref _pollInFlight, 0);
    }

    private static void CancelAndDisposeCts(ref CancellationTokenSource cts)
    {
        var old = cts;
        cts = null;
        if (old == null) return;
        try { old.Cancel(); } catch { }
        try { old.Dispose(); } catch { }
    }

    private static long NowMonotonicMs()
    {
        long freq = Stopwatch.Frequency;
        return freq > 0 ? (Stopwatch.GetTimestamp() * 1000L / freq) : Environment.TickCount;
    }

    // ── 反射初始化（严格零猜测，每类型独立变量名，满足 compat_doctor Stage 4）──

    private static void ResolveReflectionHandles()
    {
        if (_reflectResolved) return;
        _reflectResolved = true;

        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        Type dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
        if (dataType != null)
        {
            _dataCurrentStateProp = dataType.GetProperty("CurrentState", anyStatic);
            _dataIsStorageOpenProp = dataType.GetProperty("IsStorageOpen", anyStatic);
            _dataIsInCombatProp = dataType.GetProperty("IsInCombat", anyStatic);
            _dataIsInPostCombatProp = dataType.GetProperty("IsInPostCombat", anyStatic);
            _dataCardAndSkillLookupProp = dataType.GetProperty("CardAndSkillLookup", anyStatic);
            _dataCardCtrlToBoardTargetProp = dataType.GetProperty("CardControllerToBoardTarget", anyStatic);
            _dataCurrentEncounterCtrlProp = dataType.GetProperty("CurrentEncounterController", anyStatic);

            _getDataCurrentState = CompileStaticObjectGetter(_dataCurrentStateProp);
            _getDataIsStorageOpen = CompileStaticBoolGetter(_dataIsStorageOpenProp);
            _getDataIsInCombat = CompileStaticBoolGetter(_dataIsInCombatProp);
            _getDataIsInPostCombat = CompileStaticBoolGetter(_dataIsInPostCombatProp);
        }

        Type cardCtrlType = GameInspector.FindTypeSafe("CardController");
        if (cardCtrlType != null)
        {
            _cardCtrlCardDataProp = cardCtrlType.GetProperty("CardData", anyInst);
            _cardCtrlAnyDraggingProp = cardCtrlType.GetProperty("IsAnyCardDragging", anyStatic);
            _getCardAnyDragging = CompileStaticBoolGetter(_cardCtrlAnyDraggingProp);
        }

        Type encounterCtrlType = GameInspector.FindTypeSafe("EncounterController");
        _encounterCtrlType = encounterCtrlType;
        if (encounterCtrlType != null)
        {
            _encounterPortraitField = encounterCtrlType.GetField("portrait", anyInst);
        }

        Type boardMgrType = GameInspector.FindTypeSafe("BoardManager");
        if (boardMgrType != null)
        {
            _boardMgrInstanceProp = boardMgrType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            _boardMgrStorageMovingProp = boardMgrType.GetProperty("StorageMoving", anyInst);
            _boardMgrPlayerStashAnchorField = boardMgrType.GetField("playerStashAnchor", anyInst);

            _getBoardMgrInstance = CompileStaticObjectGetter(_boardMgrInstanceProp);
            _getBoardMgrStorageMoving = CompileInstanceBoolGetter(boardMgrType, _boardMgrStorageMovingProp);
            _getBoardMgrPlayerStashAnchor = CompileInstanceFieldGetter<Transform>(boardMgrType, _boardMgrPlayerStashAnchorField);
        }

        Type lookupType = GameInspector.FindTypeSafe("TheBazaar.Tooltips.CardAndSkillLookup");
        if (lookupType != null)
        {
            _lookupCardCtrlDictProp = lookupType.GetProperty("CardControllerDictionary", anyInst);
        }

        Type tooltipCtrlType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.CardTooltipController");
        if (tooltipCtrlType != null)
        {
            _tooltipCurrentCardProp = tooltipCtrlType.GetProperty("CurrentCard", anyInst);
            _tooltipCanvasContentRtProp = tooltipCtrlType.GetProperty("CanvasContentRectTransform", anyInst);
            _tooltipCurrentCardField = tooltipCtrlType.GetField("_currentCard", anyInst);
            _tooltipActiveParentField = tooltipCtrlType.GetField("activeTooltipParent", anyInst);
            _tooltipPassiveParentField = tooltipCtrlType.GetField("passiveEffectParent", anyInst);
        }

        Type skillProxyType = GameInspector.FindTypeSafe("TheBazaar.SkillProxyRenderer");
        if (skillProxyType != null)
        {
            _skillProxyCardProp = skillProxyType.GetProperty("Card", anyInst);
        }
    }

    // ── Harmony 补丁安装（全部经 SafeHarmonyPatcher + 单重载已核验签名）───────

    private static void InstallAllPatches(SafeHarmonyPatcher patcher)
    {
        if (patcher == null) return;

        var ptrParams = new[] { typeof(PointerEventData) };

        patcher.TryPatch(
            "CardController",
            "OnPointerEnter",
            parameterTypes: ptrParams,
            postfix: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnCardPointerEnterPostfix)),
            label: "AdvisorHud.CardController.OnPointerEnter");

        patcher.TryPatch(
            "CardController",
            "OnPointerExit",
            parameterTypes: ptrParams,
            postfix: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnCardPointerExitPostfix)),
            label: "AdvisorHud.CardController.OnPointerExit");

        patcher.TryPatch(
            "TheBazaar.SkillProxyRenderer",
            "OnPointerEnter",
            parameterTypes: ptrParams,
            postfix: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnSkillPointerEnterPostfix)),
            optional: true,
            label: "AdvisorHud.SkillProxyRenderer.OnPointerEnter");

        patcher.TryPatch(
            "TheBazaar.SkillProxyRenderer",
            "OnPointerExit",
            parameterTypes: ptrParams,
            postfix: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnSkillPointerExitPostfix)),
            optional: true,
            label: "AdvisorHud.SkillProxyRenderer.OnPointerExit");

        patcher.TryPatch(
            "TheBazaar.UI.Tooltips.CardTooltipController",
            "ShowTooltipController",
            postfix: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnTooltipShowPostfix)),
            label: "AdvisorHud.CardTooltipController.ShowTooltipController");

        patcher.TryPatch(
            "TheBazaar.UI.Tooltips.CardTooltipController",
            "RenderActiveEffectsTextBlock",
            postfix: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnTooltipRenderPostfix)),
            label: "AdvisorHud.CardTooltipController.RenderActiveEffectsTextBlock");

        patcher.TryPatch(
            "TheBazaar.UI.Tooltips.CardTooltipController",
            "RenderPassiveEffectTextBlock",
            postfix: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnTooltipRenderPostfix)),
            label: "AdvisorHud.CardTooltipController.RenderPassiveEffectTextBlock");

        patcher.TryPatch(
            "TheBazaar.UI.Tooltips.CardTooltipController",
            "ResetValues",
            prefix: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnTooltipResetPrefix)),
            finalizer: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnTooltipResetFinalizer)),
            label: "AdvisorHud.CardTooltipController.ResetValues");

        patcher.TryPatch(
            "TheBazaar.UI.Tooltips.CardTooltipController",
            "OnFadeOutComplete",
            postfix: AccessTools.Method(typeof(CombatAdvisorHudModule), nameof(OnTooltipFadeOutPostfix)),
            optional: true,
            label: "AdvisorHud.CardTooltipController.OnFadeOutComplete");

        patcher.LogSummary("[CombatAdvisorHud] 补丁安装汇总");
    }

    // ── Harmony 钩子回调（全部经 ModuleHost.InvokeGuarded 沙箱隔离，零闭包分配）──

    private static readonly Action<CombatAdvisorHudModule, object> s_onCardHoverEnter = static (m, o) => m.HandleCardHoverEnter(o, isSkillProxy: false);
    private static readonly Action<CombatAdvisorHudModule, object> s_onCardHoverExit = static (m, o) => m.HandleCardHoverExit(o, isSkillProxy: false);
    private static readonly Action<CombatAdvisorHudModule, object> s_onSkillHoverEnter = static (m, o) => m.HandleCardHoverEnter(o, isSkillProxy: true);
    private static readonly Action<CombatAdvisorHudModule, object> s_onSkillHoverExit = static (m, o) => m.HandleCardHoverExit(o, isSkillProxy: true);
    private static readonly Action<CombatAdvisorHudModule, object> s_onTooltipRefresh = static (m, o) => m.RefreshTooltipTriggerFooter(o);
    private static readonly Action<CombatAdvisorHudModule, object> s_onTooltipHide = static (m, o) => m.HideTooltipTriggerFooter(o);

    private static void OnCardPointerEnterPostfix(object __instance)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive || __instance == null) return;
        InvokeGuardedStatic(inst, "CardPointerEnter", __instance, s_onCardHoverEnter);
    }

    private static void OnCardPointerExitPostfix(object __instance)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive || __instance == null) return;
        InvokeGuardedStatic(inst, "CardPointerExit", __instance, s_onCardHoverExit);
    }

    private static void OnSkillPointerEnterPostfix(object __instance)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive || __instance == null) return;
        InvokeGuardedStatic(inst, "SkillPointerEnter", __instance, s_onSkillHoverEnter);
    }

    private static void OnSkillPointerExitPostfix(object __instance)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive || __instance == null) return;
        InvokeGuardedStatic(inst, "SkillPointerExit", __instance, s_onSkillHoverExit);
    }

    private static void OnTooltipShowPostfix(object __instance)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive || __instance == null) return;
        InvokeGuardedStatic(inst, "TooltipShow", __instance, s_onTooltipRefresh);
    }

    private static void OnTooltipRenderPostfix(object __instance)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive || __instance == null || _inTooltipResetDepth > 0) return;
        InvokeGuardedStatic(inst, "TooltipRender", __instance, s_onTooltipRefresh);
    }

    private static void OnTooltipResetPrefix()
    {
        _inTooltipResetDepth++;
    }

    private static Exception OnTooltipResetFinalizer(Exception __exception, object __instance)
    {
        if (_inTooltipResetDepth > 0) _inTooltipResetDepth--;
        var inst = Instance;
        if (inst != null && __instance != null)
        {
            InvokeGuardedStatic(inst, "TooltipReset", __instance, s_onTooltipHide);
        }
        return __exception;
    }

    private static void OnTooltipFadeOutPostfix(object __instance)
    {
        var inst = Instance;
        if (inst == null || __instance == null) return;
        InvokeGuardedStatic(inst, "TooltipFadeOut", __instance, s_onTooltipHide);
    }

    private static void InvokeGuardedStatic(CombatAdvisorHudModule inst, string phase, object arg, Action<CombatAdvisorHudModule, object> action)
    {
        var host = BazaarLauncherPlugin.Host;
        if (host != null)
        {
            host.InvokeGuarded(inst.Manifest.Id, phase, inst, arg, action);
        }
        else
        {
            try { action(inst, arg); }
            catch (Exception ex) { DiagLog.SwallowOnce("CombatAdvisorHud." + phase, ex); }
        }
    }

    // ── 主线程轻量化心跳（零每帧 GC、仅在局内运行）────────────────────────────

    private void OnMainThreadTick()
    {
        if (!_moduleActive) return;

        // 1. 检测设置页热更新（单次整数读取，零开销）
        int cfgVer = BazaarLauncherPlugin.AdvisorHudConfigVersion;
        if (cfgVer != _appliedConfigVersion)
        {
            _appliedConfigVersion = cfgVer;
            ApplyConfigToUi(force: false);
        }

        float nowUnscaled = Time.unscaledTime;

        // 2. 低频刷新原生中文字库（一旦锁定原生 Noto 自动短路）
        if (nowUnscaled >= _nextFontCheckTime)
        {
            _nextFontCheckTime = nowUnscaled + 2.5f;
            _ui.RefreshNativeAssetsIfNeeded();
        }

        bool hudEnabled = IsHudMasterEnabled();
        if (!hudEnabled)
        {
            _cachedInRunState = false;
        }
        else if (nowUnscaled >= _nextInRunProbeTime)
        {
            _nextInRunProbeTime = nowUnscaled + 0.15f;
            _cachedInRunState = IsInActiveRun();
        }
        bool inRun = hudEnabled && _cachedInRunState;

        // 3. 进局/离局切换：离局立即断 SSE、取消在途请求并隐藏全部 HUD
        if (inRun != _wasInRun)
        {
            _wasInRun = inRun;
            if (inRun)
            {
                OnEnteredActiveRun();
            }
            else
            {
                OnExitedActiveRun();
            }
        }

        if (!inRun)
        {
            SetAllHudVisibility(false);
            return;
        }

        // 4. 检测热切服或重登：引用快速路径避免每帧 TrimEnd 分配，变更时自动重连 SSE 并刷新
        int authGen = NameAuth.AuthGeneration;
        string rawSrv = BazaarLauncherPlugin.ServerBase?.Value ?? string.Empty;
        if (authGen != _lastAuthGeneration || !ReferenceEquals(rawSrv, _lastServerBaseRaw))
        {
            _lastServerBaseRaw = rawSrv;
            string srvBase = NameAuth.GetServerBaseUrl();
            if (authGen != _lastAuthGeneration || !string.Equals(srvBase, _lastServerBase, StringComparison.OrdinalIgnoreCase))
            {
                _lastAuthGeneration = authGen;
                _lastServerBase = srvBase;
                RestartSseSubscription();
                TriggerStatePollAsync();
            }
        }

        // 5. 快捷键展开/收起曲线面板（F6 默认，仅在按下当帧检查输入框焦点，消除每帧 2 次 GetComponent）
        if (IsCurvePanelFeatureEnabled() && WasToggleHotkeyPressedThisFrame())
        {
            ToggleCurvePanelExpanded();
        }

        // 6. 读取游戏局内状态变更（零装箱编译委托 + StateName 0.15s 降频/引用变更触发，彻底消除每帧反射与拼串）
        bool storageOpen = ReadIsStorageOpen();
        bool inCombat = ReadIsInCombat();
        bool inPostCombat = ReadIsInPostCombat();
        bool boolStateChanged = storageOpen != _lastStorageOpen
            || inCombat != _lastInCombat
            || inPostCombat != _lastInPostCombat;

        bool localStateChanged = boolStateChanged;
        if (boolStateChanged || nowUnscaled >= _nextLocalStateProbeTime)
        {
            _nextLocalStateProbeTime = nowUnscaled + 0.15f;
            object curState = ReadDataCurrentStateObj();
            int stateNameInt = ReadRunStateNameInt(curState);
            if (!ReferenceEquals(curState, _lastObservedStateObj) || stateNameInt != _lastObservedStateNameInt)
            {
                _lastObservedStateObj = curState;
                _lastObservedStateNameInt = stateNameInt;
                localStateChanged = true;
            }
        }

        if (localStateChanged)
        {
            _lastStorageOpen = storageOpen;
            _lastInCombat = inCombat;
            _lastInPostCombat = inPostCombat;
            long nowMs = NowMonotonicMs();
            if (nowMs - _lastContextRefreshMs >= 800L)
            {
                _lastContextRefreshMs = nowMs;
                TriggerStatePollAsync();
            }
        }

        // 7. SSE 断线或心跳超时时自动降级为轻量轮询 GET /api/advisor/state
        long tickNowMs = NowMonotonicMs();
        bool sseStale = !_sseConnected || (tickNowMs - Interlocked.Read(ref _lastStateReceivedMs) > 18_000L);
        if (sseStale && tickNowMs - Interlocked.Read(ref _lastFallbackPollMs) >= 3500L)
        {
            Interlocked.Exchange(ref _lastFallbackPollMs, tickNowMs);
            TriggerStatePollAsync();
        }

        // 8. 悬停预览 120ms 防抖派发检查
        if (IsHoverPreviewFeatureEnabled() && !IsAnyCardDragging())
        {
            int horizonSec = GetConfiguredWindowSeconds();
            if (_hoverSm.PollShouldDispatch(tickNowMs, horizonSec,
                out string candId, out string candType, out string targetId, out int targetSocket))
            {
                DispatchHoverPreviewAsync(candId, candType, targetId, targetSocket, horizonSec);
            }
        }
        else if (_hoverSm.HasHover)
        {
            _hoverSm.Clear();
            CancelPreviewRequestAndClear();
        }

        // 9. 应用最新服务端状态与预览数据到 UI（仅在脏标记触发时刷新文本与曲线网格）
        if (_stateDirty)
        {
            _stateDirty = false;
            ApplyLatestStateToUi();
        }
        if (_previewDirty)
        {
            _previewDirty = false;
            ApplyActivePreviewToUi();
        }

        // 10. 更新世界投影锚点（野怪徽标 & 背包摘要条）与可见性
        UpdateCurvePanelVisibility();
        UpdateWorldAnchoredOverlays(storageOpen, inCombat, inPostCombat);
    }

    private void OnEnteredActiveRun()
    {
        _lastAuthGeneration = NameAuth.AuthGeneration;
        _lastServerBaseRaw = BazaarLauncherPlugin.ServerBase?.Value ?? string.Empty;
        _lastServerBase = NameAuth.GetServerBaseUrl();
        _lastStorageOpen = ReadIsStorageOpen();
        _lastInCombat = ReadIsInCombat();
        _lastInPostCombat = ReadIsInPostCombat();
        _lastObservedStateObj = null;
        _lastObservedStateNameInt = int.MinValue;
        _nextLocalStateProbeTime = 0f;
        _stateDirty = true;
        _previewDirty = true;
        RestartSseSubscription();
        TriggerStatePollAsync();
    }

    private void OnExitedActiveRun()
    {
        lock (_asyncLock)
        {
            CancelAndDisposeCts(ref _sseCts);
            CancelAndDisposeCts(ref _previewCts);
            _monsterMoreInFlight.Clear();
            _monsterMoreInFlightCount = 0;
        }
        _sseConnected = false;
        _latestState = null;
        _activePreview = null;
        _lastObservedStateObj = null;
        _lastObservedStateNameInt = int.MinValue;
        _hasStashAnchoredPos = false;
        _hoverSm.Clear();
        _curveGraphic?.ClearAll();
        SetAllHudVisibility(false);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Part 3: 数据同步链路（SSE GET /api/advisor/events + 降级轮询 + 预览 + 追加采样）
    // ═════════════════════════════════════════════════════════════════════════

    private void RestartSseSubscription()
    {
        string baseUrl = NameAuth.GetServerBaseUrl();
        if (string.IsNullOrWhiteSpace(baseUrl) || !_moduleActive) return;

        CancellationToken token;
        lock (_asyncLock)
        {
            CancelAndDisposeCts(ref _sseCts);
            if (_moduleCts == null || _moduleCts.IsCancellationRequested)
            {
                _moduleCts = HttpClientHub.CreateLinkedCts();
            }
            _sseCts = CancellationTokenSource.CreateLinkedTokenSource(_moduleCts.Token);
            token = _sseCts.Token;
        }

        string sseUrl = baseUrl + "/api/advisor/events";
        _ = Task.Run(() => RunAdvisorSseLoopAsync(sseUrl, token), token);
    }

    private async Task RunAdvisorSseLoopAsync(string sseUrl, CancellationToken token)
    {
        int backoffMs = 1000;
        var dataBuf = new StringBuilder(4096);

        try
        {
            while (!token.IsCancellationRequested)
            {
                _sseConnected = false;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, sseUrl);
                    NameAuth.ApplyAuthHeaders(req);
                    req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");

                    using var resp = await HttpClientHub.SseClient.SendAsync(
                        req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                    if (!resp.IsSuccessStatusCode)
                    {
                        int code = (int)resp.StatusCode;
                        backoffMs = code == 404
                            ? Math.Min(20_000, Math.Max(backoffMs * 2, 6000))
                            : Math.Min(15_000, backoffMs * 2);
                        await Task.Delay(backoffMs, token).ConfigureAwait(false);
                        continue;
                    }

                    backoffMs = 1000;
                    _sseConnected = true;
                    Interlocked.Exchange(ref _lastStateReceivedMs, NowMonotonicMs());

                    using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    // netstandard2.1 无 ReadLineAsync(ct)：注册取消回调立即 Dispose(stream) 唤醒挂起读取，零线程挂死
                    using var cancelCloseReg = token.Register(() =>
                    {
                        try { stream.Dispose(); } catch { }
                    });
                    using var reader = new StreamReader(stream, Encoding.UTF8);

                    string currentEvent = string.Empty;
                    dataBuf.Clear();

                    while (!token.IsCancellationRequested)
                    {
                        string line;
                        try
                        {
                            line = await reader.ReadLineAsync().ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException) when (token.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (IOException) when (token.IsCancellationRequested)
                        {
                            break;
                        }

                        if (line == null) break;

                        if (line.Length == 0)
                        {
                            if (dataBuf.Length > 0)
                            {
                                ProcessSseEventPayload(currentEvent, dataBuf.ToString());
                                dataBuf.Clear();
                            }
                            currentEvent = string.Empty;
                            continue;
                        }

                        if (line[0] == ':')
                        {
                            // 心跳注释行，刷新存活时间戳
                            Interlocked.Exchange(ref _lastStateReceivedMs, NowMonotonicMs());
                            continue;
                        }

                        if (line.StartsWith("event:", StringComparison.Ordinal))
                        {
                            currentEvent = line.Substring(6).Trim();
                            continue;
                        }

                        if (line.StartsWith("data:", StringComparison.Ordinal))
                        {
                            string chunk = line.Substring(5).TrimStart();
                            if (dataBuf.Length > 0) dataBuf.Append('\n');
                            dataBuf.Append(chunk);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    DiagLog.SwallowOnce("CombatAdvisorHud.Sse", ex);
                }

                _sseConnected = false;
                if (token.IsCancellationRequested) break;
                try
                {
                    await Task.Delay(backoffMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                backoffMs = Math.Min(15_000, backoffMs * 2);
            }
        }
        finally
        {
            _sseConnected = false;
        }
    }

    private void ProcessSseEventPayload(string eventName, string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return;
        Interlocked.Exchange(ref _lastStateReceivedMs, NowMonotonicMs());

        if (!string.IsNullOrEmpty(eventName)
            && !string.Equals(eventName, "state", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(eventName, "message", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string trimmed = payload.Trim();
        if (!trimmed.StartsWith("{", StringComparison.Ordinal)) return;

        var parsed = AdvisorHudCore.ParseStateJson(trimmed);
        if (parsed != null)
        {
            AcceptNewState(parsed);
        }
    }

    private void TriggerStatePollAsync()
    {
        if (!_moduleActive) return;
        if (Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0) return;

        CancellationToken token;
        lock (_asyncLock)
        {
            if (_moduleCts == null || _moduleCts.IsCancellationRequested)
            {
                Interlocked.Exchange(ref _pollInFlight, 0);
                return;
            }
            token = _moduleCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var resp = await NameAuth.GetJsonAsync("/api/advisor/state", token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
                {
                    var parsed = AdvisorHudCore.ParseStateJson(resp.Body);
                    if (parsed != null)
                    {
                        Interlocked.Exchange(ref _lastStateReceivedMs, NowMonotonicMs());
                        AcceptNewState(parsed);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                DiagLog.SwallowOnce("CombatAdvisorHud.PollState", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _pollInFlight, 0);
            }
        }, token);
    }

    private void AcceptNewState(AdvisorStateDto next)
    {
        if (next == null) return;
        _latestState = next;
        _stateDirty = true;

        if (_hoverSm.OnBoardFingerprintChanged(next.Fingerprint))
        {
            // 盘面变更使旧预览失效，立即清除旧紫红曲线（若鼠标仍悬停，防抖后自动按新盘面重算）
            var prev = _activePreview;
            if (prev != null && !string.Equals(prev.BaselineFingerprint, next.Fingerprint, StringComparison.Ordinal))
            {
                _activePreview = null;
                _previewDirty = true;
            }
        }
    }

    private void RequestMonsterMoreSamples(string encounterInstanceId, int currentSamples)
    {
        if (string.IsNullOrWhiteSpace(encounterInstanceId) || !_moduleActive) return;
        int targetSamples = AdvisorHudCore.GetNextMonsterSampleTier(currentSamples);
        if (targetSamples <= currentSamples) return;

        CancellationToken token;
        lock (_asyncLock)
        {
            if (_moduleCts == null || _moduleCts.IsCancellationRequested) return;
            if (!_monsterMoreInFlight.Add(encounterInstanceId)) return;
            _monsterMoreInFlightCount = _monsterMoreInFlight.Count;
            token = _moduleCts.Token;
        }

        _stateDirty = true; // 立即将对应按钮切换为 "..."

        _ = Task.Run(async () =>
        {
            try
            {
                var payload = new
                {
                    encounterInstanceId = encounterInstanceId,
                    targetSamples = targetSamples,
                };
                var resp = await NameAuth.PostJsonAsync("/api/advisor/monster-more", payload, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
                {
                    var updated = AdvisorHudCore.ParseMonsterMoreJson(resp.Body);
                    if (updated != null)
                    {
                        MergeUpdatedMonster(updated);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                DiagLog.SwallowOnce("CombatAdvisorHud.MonsterMore", ex);
            }
            finally
            {
                lock (_asyncLock)
                {
                    _monsterMoreInFlight.Remove(encounterInstanceId);
                    _monsterMoreInFlightCount = _monsterMoreInFlight.Count;
                }
                _stateDirty = true;
            }
        }, token);
    }

    private void MergeUpdatedMonster(AdvisorMonsterDto updated)
    {
        var cur = _latestState;
        if (cur == null || cur.Monsters == null) return;
        for (int i = 0; i < cur.Monsters.Count; i++)
        {
            var m = cur.Monsters[i];
            if (m != null && string.Equals(m.EncounterInstanceId, updated.EncounterInstanceId, StringComparison.OrdinalIgnoreCase))
            {
                cur.Monsters[i] = updated;
                _stateDirty = true;
                return;
            }
        }
        cur.Monsters.Add(updated);
        _stateDirty = true;
    }

    // ── ④ 悬停第 4 条紫红预览曲线（120ms 防抖 + 划走即取消）──────────────────

    private void HandleCardHoverEnter(object ctrlObj, bool isSkillProxy)
    {
        if (!_wasInRun || !IsHudMasterEnabled() || !IsHoverPreviewFeatureEnabled()) return;
        if (IsAnyCardDragging()) return;

        object cardObj = isSkillProxy
            ? ReadSkillProxyCard(ctrlObj)
            : ReadCardControllerCardData(ctrlObj);
        if (cardObj == null) return;

        string instanceId = GameInspector.GetMember(cardObj, "InstanceId")?.ToString();
        if (string.IsNullOrWhiteSpace(instanceId)) return;

        // 1. 优先匹配服务端 /api/advisor/state 下发的权威候选列表（覆盖商店/技能/升级/附魔/事件）
        string candidateType = null;
        string targetInstanceId = string.Empty;
        int targetSocket = -1;

        var st = _latestState;
        if (st?.Candidates != null)
        {
            for (int i = 0; i < st.Candidates.Count; i++)
            {
                var c = st.Candidates[i];
                if (c != null && string.Equals(c.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
                {
                    candidateType = string.IsNullOrWhiteSpace(c.CandidateType) ? "shop" : c.CandidateType;
                    break;
                }
            }
        }

        // 2. 若 SSE 尚未到达最新候选列表，按 SelectionSet / 非己方手牌背包规则安全推断，避免误触己方常规卡牌
        if (string.IsNullOrEmpty(candidateType))
        {
            string cardTypeStr = GameInspector.GetMember(cardObj, "Type")?.ToString() ?? string.Empty;
            if (string.Equals(cardTypeStr, "CombatEncounter", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cardTypeStr, "PvpEncounter", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            bool inSelection = IsInstanceInCurrentSelectionSet(instanceId);
            if (!inSelection)
            {
                return;
            }

            if (string.Equals(cardTypeStr, "Skill", StringComparison.OrdinalIgnoreCase))
                candidateType = "skill";
            else if (string.Equals(cardTypeStr, "EventEncounter", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cardTypeStr, "EncounterStep", StringComparison.OrdinalIgnoreCase))
                candidateType = "event";
            else
                candidateType = "shop";
        }

        bool changed = _hoverSm.OnHoverEnter(instanceId, candidateType, targetInstanceId, targetSocket, NowMonotonicMs());
        if (changed)
        {
            CancelPreviewRequestAndClear();
        }
    }

    private void HandleCardHoverExit(object ctrlObj, bool isSkillProxy)
    {
        object cardObj = isSkillProxy
            ? ReadSkillProxyCard(ctrlObj)
            : ReadCardControllerCardData(ctrlObj);
        string instanceId = cardObj != null ? GameInspector.GetMember(cardObj, "InstanceId")?.ToString() : string.Empty;

        if (_hoverSm.OnHoverExit(instanceId))
        {
            CancelPreviewRequestAndClear();
        }
    }

    private void CancelPreviewRequestAndClear()
    {
        Interlocked.Increment(ref _previewRequestSeq);
        lock (_asyncLock)
        {
            CancelAndDisposeCts(ref _previewCts);
        }
        if (_activePreview != null)
        {
            _activePreview = null;
            _previewDirty = true;
        }
    }

    private void DispatchHoverPreviewAsync(
        string candidateInstanceId,
        string candidateType,
        string targetInstanceId,
        int targetSocket,
        int horizonSec)
    {
        if (!_moduleActive || string.IsNullOrWhiteSpace(candidateInstanceId)) return;

        int reqSeq = Interlocked.Increment(ref _previewRequestSeq);
        CancellationToken token;
        lock (_asyncLock)
        {
            CancelAndDisposeCts(ref _previewCts);
            if (_moduleCts == null || _moduleCts.IsCancellationRequested) return;
            _previewCts = CancellationTokenSource.CreateLinkedTokenSource(_moduleCts.Token);
            token = _previewCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var payload = new
                {
                    candidateInstanceId = candidateInstanceId,
                    candidateType = string.IsNullOrWhiteSpace(candidateType) ? "shop" : candidateType,
                    targetInstanceId = string.IsNullOrWhiteSpace(targetInstanceId) ? null : targetInstanceId,
                    targetSocket = targetSocket >= 0 ? (int?)targetSocket : null,
                    horizonSec = horizonSec,
                };

                var resp = await NameAuth.PostJsonAsync("/api/advisor/preview", payload, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || Volatile.Read(ref _previewRequestSeq) != reqSeq) return;
                if (!resp.Ok || string.IsNullOrWhiteSpace(resp.Body)) return;

                var preview = AdvisorHudCore.ParsePreviewJson(resp.Body);
                if (preview != null && preview.Ok && _hoverSm.IsStillTargeting(candidateInstanceId))
                {
                    _activePreview = preview;
                    _previewDirty = true;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                DiagLog.SwallowOnce("CombatAdvisorHud.Preview", ex);
            }
        }, token);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Part 4: 原生 CardTooltipController 底部 0-X 秒触发链子行（能力 ⑤）
    // ═════════════════════════════════════════════════════════════════════════

    private void RefreshTooltipTriggerFooter(object tooltipCtrlObj)
    {
        if (tooltipCtrlObj is not Component ctrlComp || ctrlComp == null) return;

        if (!IsHudMasterEnabled() || !IsTooltipTriggerChainFeatureEnabled() || !IsInActiveRun())
        {
            HideTooltipTriggerFooter(tooltipCtrlObj);
            return;
        }

        var st = _latestState;
        if (st?.Board == null || st.Board.Cards == null || st.Board.Cards.Count == 0)
        {
            HideTooltipTriggerFooter(tooltipCtrlObj);
            return;
        }

        object cardObj = ReadTooltipCurrentCard(tooltipCtrlObj);
        if (cardObj == null)
        {
            HideTooltipTriggerFooter(tooltipCtrlObj);
            return;
        }

        // 仅对己方场上物品/技能展示触发链（拒绝敌方/商店/遭遇卡误标）
        object owner = GameInspector.GetMember(cardObj, "Owner");
        string ownerId = owner != null ? GameInspector.GetMember(owner, "CombatantId")?.ToString() : null;
        if (!string.IsNullOrEmpty(ownerId) && !string.Equals(ownerId, "Player", StringComparison.OrdinalIgnoreCase))
        {
            HideTooltipTriggerFooter(tooltipCtrlObj);
            return;
        }

        string instanceId = GameInspector.GetMember(cardObj, "InstanceId")?.ToString() ?? string.Empty;
        string templateId = GameInspector.GetMember(cardObj, "TemplateId")?.ToString() ?? string.Empty;
        int windowSec = GetConfiguredWindowSeconds();

        string summary = AdvisorHudCore.BuildTooltipTriggerSummary(st.Board, instanceId, templateId, windowSec);
        if (string.IsNullOrWhiteSpace(summary))
        {
            HideTooltipTriggerFooter(tooltipCtrlObj);
            return;
        }

        var footer = GetOrCreateTooltipFooter(ctrlComp);
        if (footer == null || footer.Root == null || footer.Text == null) return;

        _ui.RefreshNativeAssetsIfNeeded();
        if (_ui.Font != null && footer.Text.font != _ui.Font)
        {
            footer.Text.font = _ui.Font;
        }

        float nativeFontSize = ResolveNativeTooltipFontSize(ctrlComp);
        float baseTooltipSize = Mathf.Clamp(nativeFontSize * 0.80f, 18f, 24f);
        int fontMode = BazaarLauncherPlugin.AdvisorFontSizeMode?.Value ?? 1;
        float adjustedSize = fontMode == 0
            ? Mathf.Clamp(baseTooltipSize - 2f, 16f, 24f)
            : (fontMode == 2 ? Mathf.Clamp(baseTooltipSize + 2f, 18f, 26f) : baseTooltipSize);
        footer.Text.fontSize = Mathf.Round(adjustedSize);
        footer.Text.text = summary;
        if (!footer.Root.activeSelf)
        {
            footer.Root.SetActive(true);
        }
        footer.Root.transform.SetAsLastSibling();
        footer.Text.ForceMeshUpdate();

        if (footer.BoxRect != null)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(footer.BoxRect);
        }
        if (footer.LayoutParent != null)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(footer.LayoutParent);
        }
    }

    private float ResolveNativeTooltipFontSize(Component tooltipCtrl)
    {
        if (tooltipCtrl == null) return 24f;
        try
        {
            GameObject activeParent = _tooltipActiveParentField?.GetValue(tooltipCtrl) as GameObject;
            float size = TryFindFirstNativeTmpFontSize(activeParent);
            if (size >= 10f) return size;

            GameObject passiveParent = _tooltipPassiveParentField?.GetValue(tooltipCtrl) as GameObject;
            size = TryFindFirstNativeTmpFontSize(passiveParent);
            if (size >= 10f) return size;

            size = TryFindFirstNativeTmpFontSize(tooltipCtrl.gameObject);
            if (size >= 10f) return size;
        }
        catch { }
        return 24f;
    }

    private static float TryFindFirstNativeTmpFontSize(GameObject root)
    {
        if (root == null) return 0f;
        var texts = root.GetComponentsInChildren<TMP_Text>(includeInactive: true);
        if (texts == null) return 0f;
        for (int i = 0; i < texts.Length; i++)
        {
            var t = texts[i];
            if (t == null || t.fontSize < 10f) continue;
            if (IsUnderAdvisorTooltipFooter(t.transform)) continue;
            return t.fontSize;
        }
        return 0f;
    }

    private static bool IsUnderAdvisorTooltipFooter(Transform tr)
    {
        Transform cur = tr;
        while (cur != null)
        {
            if (string.Equals(cur.name, TooltipFooterName, StringComparison.Ordinal)) return true;
            cur = cur.parent;
        }
        return false;
    }

    private void HideTooltipTriggerFooter(object tooltipCtrlObj)
    {
        if (tooltipCtrlObj is not Component ctrlComp || ctrlComp == null) return;
        int key = ctrlComp.GetInstanceID();
        if (_tooltipFooters.TryGetValue(key, out var entry))
        {
            if (entry?.Root != null && entry.Root.activeSelf)
            {
                entry.Root.SetActive(false);
                if (entry.LayoutParent != null)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(entry.LayoutParent);
                }
            }
        }
    }

    private TooltipFooterEntry GetOrCreateTooltipFooter(Component tooltipCtrl)
    {
        int key = tooltipCtrl.GetInstanceID();
        if (_tooltipFooters.TryGetValue(key, out var existing))
        {
            if (existing?.Root != null) return existing;
            _tooltipFooters.Remove(key);
        }

        _ui.EnsureInitialized();

        // 优先挂入原版主动/被动效果栏所在的 VerticalLayoutGroup 末尾，自动跟随缩放且绝不破坏原版 TMP 链接索引
        Transform attachParent = null;
        bool insideLayoutGroup = false;

        GameObject passiveParent = _tooltipPassiveParentField?.GetValue(tooltipCtrl) as GameObject;
        GameObject activeParent = _tooltipActiveParentField?.GetValue(tooltipCtrl) as GameObject;
        Transform effectContainer = passiveParent != null ? passiveParent.transform.parent : (activeParent != null ? activeParent.transform.parent : null);

        if (effectContainer != null && effectContainer.GetComponent<LayoutGroup>() != null)
        {
            attachParent = effectContainer;
            insideLayoutGroup = true;
        }
        else
        {
            RectTransform contentRt = _tooltipCanvasContentRtProp?.GetValue(tooltipCtrl) as RectTransform;
            attachParent = contentRt != null ? contentRt : tooltipCtrl.transform;
            insideLayoutGroup = attachParent.GetComponent<LayoutGroup>() != null;
        }

        if (attachParent == null) return null;

        var existingChild = attachParent.Find(TooltipFooterName);
        if (existingChild != null)
        {
            UnityEngine.Object.Destroy(existingChild.gameObject);
        }

        var box = _ui.CreateBox(
            TooltipFooterName,
            attachParent,
            new Color(0.08f, 0.06f, 0.10f, 0.92f),
            rounded: true,
            raycastTarget: false);
        _ui.AddOutlineOverlay(box.transform, new Color(0.70f, 0.56f, 0.20f, 0.72f));

        var boxRt = (RectTransform)box.transform;
        if (insideLayoutGroup)
        {
            var vlg = box.AddComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(10, 10, 6, 6);
            vlg.childAlignment = TextAnchor.UpperLeft;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            var csf = box.AddComponent<ContentSizeFitter>();
            csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var le = box.AddComponent<LayoutElement>();
            le.flexibleWidth = 1f;
            le.flexibleHeight = 0f;
        }
        else
        {
            boxRt.anchorMin = new Vector2(0f, 0f);
            boxRt.anchorMax = new Vector2(1f, 0f);
            boxRt.pivot = new Vector2(0.5f, 1f);
            boxRt.anchoredPosition = new Vector2(0f, -4f);
            boxRt.sizeDelta = new Vector2(0f, 0f);

            var vlg = box.AddComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(10, 10, 6, 6);
            vlg.childAlignment = TextAnchor.UpperLeft;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            var csf = box.AddComponent<ContentSizeFitter>();
            csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var le = box.AddComponent<LayoutElement>();
            le.flexibleWidth = 1f;
            le.flexibleHeight = 0f;
        }

        var tmp = _ui.CreateText(
            "TriggerSummaryText",
            box.transform,
            string.Empty,
            20f,
            NativeUguiFactory.ColGold,
            FontStyles.Normal,
            TextAlignmentOptions.TopLeft,
            wrap: true,
            raycastTarget: false);
        tmp.margin = Vector4.zero;
        tmp.overflowMode = TextOverflowModes.Overflow;
        var tmpLe = tmp.gameObject.AddComponent<LayoutElement>();
        tmpLe.flexibleWidth = 1f;
        tmpLe.flexibleHeight = 0f;
        box.SetActive(false);

        var entry = new TooltipFooterEntry
        {
            Root = box,
            BoxRect = boxRt,
            Text = tmp,
            LayoutParent = attachParent as RectTransform,
        };
        _tooltipFooters[key] = entry;
        return entry;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Part 5: 原生 uGUI 暗金 HUD 装配（复用 NativeUguiFactory，sortingOrder = 440）
    // ═════════════════════════════════════════════════════════════════════════

    private void EnsureTickerAndUiInstalled()
    {
        if (_tickerGo == null)
        {
            _tickerGo = new GameObject("BazaarCombatAdvisorHudTicker");
            UnityEngine.Object.DontDestroyOnLoad(_tickerGo);
            var ticker = _tickerGo.AddComponent<AdvisorHudTicker>();
            ticker.Owner = this;
        }

        if (_uiRootGo != null) return;

        _ui.EnsureInitialized();
        _uiRootGo = new GameObject("BazaarCombatAdvisorHudRoot");
        UnityEngine.Object.DontDestroyOnLoad(_uiRootGo);

        // sortingOrder = 440：高于 3D 棋盘与主 HUD(420)，严格低于 F8 弹窗(500)与 Toast(560)
        _hudCanvas = _ui.CreateOverlayCanvas("BazaarAdvisorHudCanvas", _uiRootGo.transform, sortingOrder: 440);
        _canvasRt = (RectTransform)_hudCanvas.transform;

        BuildMonsterWinRateBadgePool(_hudCanvas.transform);
        BuildStashDigestHud(_hudCanvas.transform);
        BuildCurvePanelHud(_hudCanvas.transform);
        SetAllHudVisibility(false);
    }

    private void DestroyAllUiAndInjectedFooters()
    {
        foreach (var kv in _tooltipFooters)
        {
            if (kv.Value?.Root != null)
            {
                UnityEngine.Object.Destroy(kv.Value.Root);
            }
        }
        _tooltipFooters.Clear();

        if (_tickerGo != null)
        {
            UnityEngine.Object.Destroy(_tickerGo);
            _tickerGo = null;
        }
        if (_uiRootGo != null)
        {
            UnityEngine.Object.Destroy(_uiRootGo);
            _uiRootGo = null;
            _hudCanvas = null;
            _canvasRt = null;
            _hasStashAnchoredPos = false;
            _curveGraphic = null;
        }

        Array.Clear(_monsterBadges, 0, _monsterBadges.Length);
        Array.Clear(_stashDigestRows, 0, _stashDigestRows.Length);
        _ui.Dispose();
    }

    // ── UI ①：野怪三选一战前胜率徽标池 ───────────────────────────────────────

    private void BuildMonsterWinRateBadgePool(Transform parent)
    {
        for (int i = 0; i < MonsterBadgePoolSize; i++)
        {
            var box = _ui.CreateBox($"AdvisorMonsterBadge_{i}", parent, NativeUguiFactory.ColPanelBg, rounded: true, raycastTarget: true);
            var rt = (RectTransform)box.transform;
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0f);
            rt.sizeDelta = new Vector2(182f, 44f);

            var border = _ui.AddOutlineOverlay(box.transform, NativeUguiFactory.ColGoldDim);

            var hlg = box.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(8, 6, 4, 4);
            hlg.spacing = 6f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            var textCol = _ui.CreateVerticalGroup("TextCol", box.transform, spacing: 1f);
            NativeUguiFactory.SetLayout(textCol, flexW: 1f, minH: 34f);

            var headline = _ui.CreateText("Headline", textCol.transform, "—", 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: false);
            NativeUguiFactory.SetLayout(headline.gameObject, minH: 18f);

            var subline = _ui.CreateText("Subline", textCol.transform, "", 10.5f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: false);
            NativeUguiFactory.SetLayout(subline.gameObject, minH: 14f);

            int slotIdx = i;
            var moreBtn = _ui.CreateButton(
                "BtnMore",
                box.transform,
                "+",
                14f,
                NativeUguiFactory.ColGoldBtn,
                NativeUguiFactory.ColGoldBtnHover,
                Color.white,
                () => OnMonsterMoreClicked(slotIdx),
                NativeUguiFactory.ColGold,
                FontStyles.Bold,
                TextAlignmentOptions.Center,
                padH: 4,
                padV: 1);
            NativeUguiFactory.SetLayout(moreBtn.Root, minW: 26f, prefW: 26f, minH: 26f, prefH: 26f);

            var drag = box.AddComponent<HudFreeDragBehavior>();
            drag.GetCurrentOffset = () => new Vector2(
                BazaarLauncherPlugin.AdvisorMonsterBadgeOffsetX?.Value ?? 0f,
                BazaarLauncherPlugin.AdvisorMonsterBadgeOffsetY?.Value ?? 0f);
            drag.OnOffsetChanged = (off, save) =>
            {
                if (BazaarLauncherPlugin.AdvisorMonsterBadgeOffsetX != null) BazaarLauncherPlugin.AdvisorMonsterBadgeOffsetX.Value = off.x;
                if (BazaarLauncherPlugin.AdvisorMonsterBadgeOffsetY != null) BazaarLauncherPlugin.AdvisorMonsterBadgeOffsetY.Value = off.y;
                if (save) BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
            };

            box.SetActive(false);
            _monsterBadges[i] = new MonsterBadgeView
            {
                Root = box,
                Rect = rt,
                Bg = box.GetComponent<Image>(),
                Border = border,
                HeadlineText = headline,
                SublineText = subline,
                MoreBtn = moreBtn,
            };
        }
    }

    private void OnMonsterMoreClicked(int slotIdx)
    {
        if (slotIdx < 0 || slotIdx >= _monsterBadges.Length) return;
        var view = _monsterBadges[slotIdx];
        if (view == null || view.BoundFrozen || string.IsNullOrWhiteSpace(view.BoundInstanceId)) return;
        RequestMonsterMoreSamples(view.BoundInstanceId, view.BoundSamples);
    }

    // ── UI ②：背包关闭实时摘要 HUD ───────────────────────────────────────────

    private void BuildStashDigestHud(Transform parent)
    {
        _stashDigestGo = _ui.CreateCard(
            "AdvisorStashDigestHud",
            parent,
            NativeUguiFactory.ColPanelBg,
            NativeUguiFactory.ColGoldDim,
            padH: 10,
            padV: 7,
            spacing: 4f);
        _stashDigestBg = _stashDigestGo.GetComponent<Image>();
        _stashDigestRt = (RectTransform)_stashDigestGo.transform;
        _stashDigestRt.anchorMin = new Vector2(0.5f, 0.5f);
        _stashDigestRt.anchorMax = new Vector2(0.5f, 0.5f);
        _stashDigestRt.pivot = new Vector2(0.5f, 0f);
        _stashDigestRt.sizeDelta = new Vector2(288f, 64f);

        var csf = _stashDigestGo.AddComponent<ContentSizeFitter>();
        csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        var hdrRow = _ui.CreateHorizontalRow("Header", _stashDigestGo.transform, spacing: 6f);
        _stashDigestTitleText = _ui.CreateText("Title", hdrRow.transform, "背包实时摘要", 12.5f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: false);
        NativeUguiFactory.SetLayout(_stashDigestTitleText.gameObject, flexW: 1f, minH: 18f);

        var dragHint = _ui.CreateText("DragHint", hdrRow.transform, "拖动", 11f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(dragHint.gameObject, minW: 30f, minH: 18f);

        var drag = _stashDigestGo.AddComponent<HudFreeDragBehavior>();
        drag.GetCurrentOffset = () => new Vector2(
            BazaarLauncherPlugin.AdvisorStashDigestOffsetX?.Value ?? 0f,
            BazaarLauncherPlugin.AdvisorStashDigestOffsetY?.Value ?? 0f);
        drag.OnOffsetChanged = (off, save) =>
        {
            if (BazaarLauncherPlugin.AdvisorStashDigestOffsetX != null) BazaarLauncherPlugin.AdvisorStashDigestOffsetX.Value = off.x;
            if (BazaarLauncherPlugin.AdvisorStashDigestOffsetY != null) BazaarLauncherPlugin.AdvisorStashDigestOffsetY.Value = off.y;
            if (save) BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
        };

        for (int i = 0; i < StashDigestMaxRows; i++)
        {
            var rowGo = _ui.CreateBox($"StashRow_{i}", _stashDigestGo.transform, NativeUguiFactory.ColSubCardBg, rounded: true, raycastTarget: false);
            var rowBorder = _ui.AddOutlineOverlay(rowGo.transform, new Color(0.70f, 0.56f, 0.20f, 0.35f));

            var vlg = rowGo.AddComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(7, 7, 3, 3);
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            var txt = _ui.CreateText("Txt", rowGo.transform, "", 11.5f, NativeUguiFactory.ColCream, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: true, raycastTarget: false);
            NativeUguiFactory.SetLayout(txt.gameObject, minH: 16f);

            rowGo.SetActive(false);
            _stashDigestRows[i] = new StashDigestRowView
            {
                Root = rowGo,
                Bg = rowGo.GetComponent<Image>(),
                Border = rowBorder,
                Text = txt,
            };
        }

        _stashDigestGo.SetActive(false);
    }

    // ── UI ③：左侧默认折叠暗金曲线面板 + 折叠耳标 + 折叠悬停差值条 ──────────

    private void BuildCurvePanelHud(Transform parent)
    {
        // A. 左侧折叠紧凑耳标（默认状态，绝不遮挡棋盘）
        _collapsedEarGo = _ui.CreateBox("AdvisorCollapsedEar", parent, NativeUguiFactory.ColPanelBg, rounded: true, raycastTarget: true);
        _collapsedEarBg = _collapsedEarGo.GetComponent<Image>();
        _collapsedEarRt = (RectTransform)_collapsedEarGo.transform;
        _collapsedEarRt.anchorMin = new Vector2(0f, 0.5f);
        _collapsedEarRt.anchorMax = new Vector2(0f, 0.5f);
        _collapsedEarRt.pivot = new Vector2(0f, 0.5f);
        _collapsedEarRt.anchoredPosition = new Vector2(8f, 60f);
        _collapsedEarRt.sizeDelta = new Vector2(54f, 92f);
        _ui.AddOutlineOverlay(_collapsedEarGo.transform, NativeUguiFactory.ColGold);

        var earVlg = _collapsedEarGo.AddComponent<VerticalLayoutGroup>();
        earVlg.padding = new RectOffset(5, 5, 7, 7);
        earVlg.spacing = 4f;
        earVlg.childAlignment = TextAnchor.MiddleCenter;
        earVlg.childControlWidth = true;
        earVlg.childControlHeight = true;
        earVlg.childForceExpandWidth = true;
        earVlg.childForceExpandHeight = false;

        var dotWrap = _ui.CreateHorizontalRow("DotRow", _collapsedEarGo.transform, spacing: 4f);
        dotWrap.GetComponent<HorizontalLayoutGroup>().childAlignment = TextAnchor.MiddleCenter;
        var dotGo = new GameObject("Dot", typeof(RectTransform));
        dotGo.transform.SetParent(dotWrap.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(dotGo, minW: 8f, prefW: 8f, minH: 8f, prefH: 8f);
        _collapsedEarDot = dotGo.AddComponent<Image>();
        _collapsedEarDot.sprite = _ui.CircleSprite;
        _collapsedEarDot.color = NativeUguiFactory.ColMuted;
        _collapsedEarDot.raycastTarget = false;

        _collapsedEarTitleText = _ui.CreateText("EarTitle", _collapsedEarGo.transform, "军师\n[F6]", 12f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.Center, wrap: true);
        NativeUguiFactory.SetLayout(_collapsedEarTitleText.gameObject, minH: 30f);

        _collapsedEarSubText = _ui.CreateText("EarSub", _collapsedEarGo.transform, "—", 10.5f, NativeUguiFactory.ColCream, FontStyles.Normal, TextAlignmentOptions.Center, wrap: false);
        NativeUguiFactory.SetLayout(_collapsedEarSubText.gameObject, minH: 16f);

        var earDrag = _collapsedEarGo.AddComponent<HudFreeDragBehavior>();
        earDrag.GetCurrentOffset = GetCurvePanelOffset;
        earDrag.OnOffsetChanged = SetCurvePanelOffset;

        var earBtn = _collapsedEarGo.AddComponent<Button>();
        earBtn.targetGraphic = _collapsedEarBg;
        NativeUguiFactory.ApplyButtonColors(earBtn, NativeUguiFactory.ColPanelBg, NativeUguiFactory.ColHeaderBg);
        earBtn.onClick.AddListener(() =>
        {
            if (earDrag.WasRecentlyDragged()) return;
            ToggleCurvePanelExpanded();
        });

        // B. 折叠态悬停差值轻量条（紧贴耳标右侧弹出）
        _collapsedPreviewStripGo = _ui.CreateBox("AdvisorCollapsedPreviewStrip", parent, new Color(0.11f, 0.06f, 0.16f, 0.94f), rounded: true, raycastTarget: false);
        _collapsedPreviewStripRt = (RectTransform)_collapsedPreviewStripGo.transform;
        _collapsedPreviewStripRt.anchorMin = new Vector2(0f, 0.5f);
        _collapsedPreviewStripRt.anchorMax = new Vector2(0f, 0.5f);
        _collapsedPreviewStripRt.pivot = new Vector2(0f, 0.5f);
        _collapsedPreviewStripRt.anchoredPosition = new Vector2(68f, 60f);
        _collapsedPreviewStripRt.sizeDelta = new Vector2(268f, 44f);
        _ui.AddOutlineOverlay(_collapsedPreviewStripGo.transform, VectorCurveGraphic.ColPreviewMagenta);

        var stripVlg = _collapsedPreviewStripGo.AddComponent<VerticalLayoutGroup>();
        stripVlg.padding = new RectOffset(9, 9, 5, 5);
        stripVlg.childControlWidth = true;
        stripVlg.childControlHeight = true;
        stripVlg.childForceExpandWidth = true;
        stripVlg.childForceExpandHeight = false;

        var stripCsf = _collapsedPreviewStripGo.AddComponent<ContentSizeFitter>();
        stripCsf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        stripCsf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        _collapsedPreviewStripText = _ui.CreateText("StripTxt", _collapsedPreviewStripGo.transform, "", 12f, NativeUguiFactory.ColCream, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: true);
        _collapsedPreviewStripGo.SetActive(false);

        // C. 展开态暗金实时伤害/防御曲线面板
        _curvePanelGo = _ui.CreateCard(
            "AdvisorCurvePanel",
            parent,
            NativeUguiFactory.ColPanelBg,
            NativeUguiFactory.ColGold,
            padH: 10,
            padV: 8,
            spacing: 6f);
        _curvePanelBg = _curvePanelGo.GetComponent<Image>();
        _curvePanelRt = (RectTransform)_curvePanelGo.transform;
        _curvePanelRt.anchorMin = new Vector2(0f, 0.5f);
        _curvePanelRt.anchorMax = new Vector2(0f, 0.5f);
        _curvePanelRt.pivot = new Vector2(0f, 0.5f);
        _curvePanelRt.anchoredPosition = new Vector2(10f, 40f);
        _curvePanelRt.sizeDelta = new Vector2(368f, 360f);

        var panelCsf = _curvePanelGo.AddComponent<ContentSizeFitter>();
        panelCsf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        panelCsf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        // 1. 标题拖动手柄栏
        var hdrBox = _ui.CreateBox("HeaderBar", _curvePanelGo.transform, NativeUguiFactory.ColHeaderBg, rounded: true, raycastTarget: true);
        var hdrHlg = hdrBox.AddComponent<HorizontalLayoutGroup>();
        hdrHlg.padding = new RectOffset(8, 6, 4, 4);
        hdrHlg.spacing = 6f;
        hdrHlg.childAlignment = TextAnchor.MiddleLeft;
        hdrHlg.childControlWidth = true;
        hdrHlg.childControlHeight = true;
        hdrHlg.childForceExpandWidth = false;
        hdrHlg.childForceExpandHeight = false;

        var panelDrag = hdrBox.AddComponent<HudFreeDragBehavior>();
        panelDrag.GetCurrentOffset = GetCurvePanelOffset;
        panelDrag.OnOffsetChanged = SetCurvePanelOffset;

        var sseDotGo = new GameObject("SseDot", typeof(RectTransform));
        sseDotGo.transform.SetParent(hdrBox.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(sseDotGo, minW: 8f, prefW: 8f, minH: 8f, prefH: 8f);
        _curveSseDot = sseDotGo.AddComponent<Image>();
        _curveSseDot.sprite = _ui.CircleSprite;
        _curveSseDot.color = NativeUguiFactory.ColMuted;
        _curveSseDot.raycastTarget = false;

        _curveHeaderTitleText = _ui.CreateText("Title", hdrBox.transform, "局内军师", 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: false);
        NativeUguiFactory.SetLayout(_curveHeaderTitleText.gameObject, minW: 66f, minH: 20f);

        _curveHeaderMetaText = _ui.CreateText("Meta", hdrBox.transform, "等待对局数据...", 11.5f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: false);
        NativeUguiFactory.SetLayout(_curveHeaderMetaText.gameObject, flexW: 1f, minH: 20f);

        var collapseBtn = _ui.CreateButton(
            "BtnCollapse",
            hdrBox.transform,
            "收起",
            11.5f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColBtnHover,
            NativeUguiFactory.ColCream,
            ToggleCurvePanelExpanded,
            NativeUguiFactory.ColGoldDim,
            padH: 7,
            padV: 2);
        NativeUguiFactory.SetLayout(collapseBtn.Root, minW: 48f, prefW: 52f, minH: 22f);

        // 2. 控制条 1：视图模式（综合/伤害/防御）+ 时间窗（15/30/45/60s）
        var ctrlRow1 = _ui.CreateHorizontalRow("CtrlRow1", _curvePanelGo.transform, spacing: 4f);
        (CurveChartMode Mode, string Label)[] modes =
        {
            (CurveChartMode.Combined, "综合"),
            (CurveChartMode.Damage, "伤害"),
            (CurveChartMode.Defense, "防御"),
        };
        for (int i = 0; i < modes.Length; i++)
        {
            var m = modes[i];
            var btn = _ui.CreateButton("Mode_" + m.Mode, ctrlRow1.transform, m.Label, 11.5f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
                () =>
                {
                    _chartMode = m.Mode;
                    if (_curveGraphic != null) _curveGraphic.Mode = m.Mode;
                    RefreshChartControlsAndAxisLabels();
                }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
            NativeUguiFactory.SetLayout(btn.Root, minW: 40f, prefW: 44f, minH: 22f);
            _modeChipBtns[i] = btn;
        }

        var spacer = new GameObject("Spacer", typeof(RectTransform));
        spacer.transform.SetParent(ctrlRow1.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(spacer, flexW: 1f, minH: 1f);

        for (int i = 0; i < AdvisorHudCore.WindowPresets.Length; i++)
        {
            int sec = AdvisorHudCore.WindowPresets[i];
            var btn = _ui.CreateButton("Win_" + sec, ctrlRow1.transform, $"{sec}s", 11f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
                () =>
                {
                    if (BazaarLauncherPlugin.AdvisorCurveWindowSeconds != null)
                    {
                        BazaarLauncherPlugin.AdvisorCurveWindowSeconds.Value = sec;
                        BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
                    }
                    if (_curveGraphic != null) _curveGraphic.WindowSeconds = sec;
                    ApplyLatestStateToUi();
                    RefreshChartControlsAndAxisLabels();
                }, NativeUguiFactory.ColGoldDim, padH: 5, padV: 2);
            NativeUguiFactory.SetLayout(btn.Root, minW: 34f, prefW: 38f, minH: 22f);
            _windowChipBtns[i] = btn;
        }

        // 3. 控制条 2：堆叠 / Log 轴 / 基准线 / 斩杀线
        var ctrlRow2 = _ui.CreateHorizontalRow("CtrlRow2", _curvePanelGo.transform, spacing: 5f);
        _chipStackedBtn = _ui.CreateButton("ChipStacked", ctrlRow2.transform, "堆叠构成", 11f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
            () =>
            {
                _stackedAreaMode = !_stackedAreaMode;
                if (_curveGraphic != null) _curveGraphic.StackedAreaMode = _stackedAreaMode;
                RefreshChartControlsAndAxisLabels();
            }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(_chipStackedBtn.Root, flexW: 1f, minH: 22f);

        _chipLogBtn = _ui.CreateButton("ChipLog", ctrlRow2.transform, "Log轴", 11f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
            () =>
            {
                bool nextLog = !GetConfiguredLogScale();
                if (BazaarLauncherPlugin.AdvisorCurveLogScale != null)
                {
                    BazaarLauncherPlugin.AdvisorCurveLogScale.Value = nextLog;
                    BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
                }
                if (_curveGraphic != null) _curveGraphic.LogScale = nextLog;
                RefreshChartControlsAndAxisLabels();
            }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(_chipLogBtn.Root, flexW: 1f, minH: 22f);

        _chipBaselineBtn = _ui.CreateButton("ChipBaseline", ctrlRow2.transform, "基准线", 11f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
            () =>
            {
                _showBaseline = !_showBaseline;
                if (_curveGraphic != null) _curveGraphic.ShowBaseline = _showBaseline;
                RefreshChartControlsAndAxisLabels();
            }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(_chipBaselineBtn.Root, flexW: 1f, minH: 22f);

        _chipKillLineBtn = _ui.CreateButton("ChipKillLine", ctrlRow2.transform, "斩杀线", 11f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
            () =>
            {
                _showKillLine = !_showKillLine;
                if (_curveGraphic != null) _curveGraphic.ShowKillLine = _showKillLine;
                RefreshChartControlsAndAxisLabels();
            }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(_chipKillLineBtn.Root, flexW: 1f, minH: 22f);

        // 4. KPI 摘要栏
        var kpiRow = _ui.CreateHorizontalRow("KpiRow", _curvePanelGo.transform, spacing: 6f);
        _curveKpiDmgText = _ui.CreateText("KpiDmg", kpiRow.transform, "总伤 0", 12f, new Color(0.96f, 0.42f, 0.38f, 1f), FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: false);
        NativeUguiFactory.SetLayout(_curveKpiDmgText.gameObject, flexW: 1f, minH: 18f);

        _curveKpiDefText = _ui.CreateText("KpiDef", kpiRow.transform, "总防 0", 12f, new Color(0.28f, 0.78f, 0.98f, 1f), FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: false);
        NativeUguiFactory.SetLayout(_curveKpiDefText.gameObject, flexW: 1f, minH: 18f);

        _curveKpiKillText = _ui.CreateText("KpiKill", kpiRow.transform, "斩杀 —", 12f, new Color(1.0f, 0.62f, 0.28f, 1f), FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: false);
        NativeUguiFactory.SetLayout(_curveKpiKillText.gameObject, flexW: 1f, minH: 18f);

        _curveKpiTargetText = _ui.CreateText("KpiTarget", kpiRow.transform, "木桩 —", 11f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(_curveKpiTargetText.gameObject, minW: 64f, minH: 18f);

        // 5. 零分配矢量曲线画布容器（166px 高度）
        var chartBox = _ui.CreateBox("ChartBox", _curvePanelGo.transform, new Color(0.04f, 0.04f, 0.07f, 0.96f), rounded: true, raycastTarget: false);
        NativeUguiFactory.SetLayout(chartBox, minH: 166f, prefH: 166f);
        _ui.AddOutlineOverlay(chartBox.transform, new Color(0.70f, 0.56f, 0.20f, 0.45f));

        var curveGo = new GameObject("VectorCurve", typeof(RectTransform));
        curveGo.transform.SetParent(chartBox.transform, worldPositionStays: false);
        var curveRt = (RectTransform)curveGo.transform;
        curveRt.anchorMin = Vector2.zero;
        curveRt.anchorMax = Vector2.one;
        curveRt.offsetMin = new Vector2(36f, 18f);
        curveRt.offsetMax = new Vector2(-8f, -6f);
        _curveGraphic = curveGo.AddComponent<VectorCurveGraphic>();
        _curveGraphic.Mode = _chartMode;
        _curveGraphic.StackedAreaMode = _stackedAreaMode;
        _curveGraphic.LogScale = GetConfiguredLogScale();
        _curveGraphic.WindowSeconds = GetConfiguredWindowSeconds();
        _curveGraphic.ShowBaseline = _showBaseline;
        _curveGraphic.ShowKillLine = _showKillLine;

        // 纵轴刻度标签（左内侧）
        _axisYTopText = _ui.CreateText("AxisYTop", chartBox.transform, "100", 10f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.TopRight, wrap: false);
        SetCornerRect(_axisYTopText.rectTransform, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(2f, -4f), new Vector2(32f, 14f));

        _axisYMidText = _ui.CreateText("AxisYMid", chartBox.transform, "50", 10f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.MidlineRight, wrap: false);
        SetCornerRect(_axisYMidText.rectTransform, new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(0f, 0.5f), new Vector2(2f, 6f), new Vector2(32f, 14f));

        var axisYZero = _ui.CreateText("AxisYZero", chartBox.transform, "0", 10f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.BottomRight, wrap: false);
        SetCornerRect(axisYZero.rectTransform, new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(2f, 16f), new Vector2(32f, 14f));

        // 横轴时间标签（底部）
        var axisX0 = _ui.CreateText("AxisX0", chartBox.transform, "0s", 10f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.BottomLeft, wrap: false);
        SetCornerRect(axisX0.rectTransform, new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(38f, 2f), new Vector2(34f, 14f));

        _axisXMidText = _ui.CreateText("AxisXMid", chartBox.transform, "15s", 10f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.Bottom, wrap: false);
        SetCornerRect(_axisXMidText.rectTransform, new Vector2(0.55f, 0f), new Vector2(0.55f, 0f), new Vector2(0.5f, 0f), new Vector2(0f, 2f), new Vector2(40f, 14f));

        _axisXMaxText = _ui.CreateText("AxisXMax", chartBox.transform, "30s", 10f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.BottomRight, wrap: false);
        SetCornerRect(_axisXMaxText.rectTransform, new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(-8f, 2f), new Vector2(40f, 14f));

        // 6. 图例行
        _curveLegendText = _ui.CreateText("Legend", _curvePanelGo.transform, "", 10.5f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: false);
        NativeUguiFactory.SetLayout(_curveLegendText.gameObject, minH: 15f);

        // 7. 紫红悬停预览差值横幅（悬停商店/技能/附魔/事件候选时显露）
        _previewBannerGo = _ui.CreateCard(
            "HoverPreviewBanner",
            _curvePanelGo.transform,
            new Color(0.14f, 0.06f, 0.19f, 0.96f),
            VectorCurveGraphic.ColPreviewMagenta,
            padH: 8,
            padV: 5,
            spacing: 2f);
        _previewBannerTitleText = _ui.CreateText("PrevTitle", _previewBannerGo.transform, "", 11.5f, new Color(0.95f, 0.65f, 1.0f, 1f), FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: true);
        _previewBannerDetailText = _ui.CreateText("PrevDetail", _previewBannerGo.transform, "", 11f, NativeUguiFactory.ColCream, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: true);
        _previewBannerGo.SetActive(false);

        // 8. 控制统计底栏
        _controlStatsText = _ui.CreateText("ControlStats", _curvePanelGo.transform, "控制：减速 0 · 冰冻 0", 11f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.MidlineLeft, wrap: true);
        NativeUguiFactory.SetLayout(_controlStatsText.gameObject, minH: 16f);

        _collapsedEarGo.SetActive(false);
        _curvePanelGo.SetActive(false);
        RefreshChartControlsAndAxisLabels();
    }

    private static void SetCornerRect(RectTransform rt, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 pos, Vector2 size)
    {
        rt.anchorMin = anchorMin;
        rt.anchorMax = anchorMax;
        rt.pivot = pivot;
        rt.anchoredPosition = pos;
        rt.sizeDelta = size;
    }

    // ── 配置热同步与状态渲染 ──────────────────────────────────────────────────

    private void ApplyConfigToUi(bool force)
    {
        if (_uiRootGo == null) return;

        float opacity = Mathf.Clamp(BazaarLauncherPlugin.AdvisorPanelOpacity?.Value ?? 0.90f, 0.30f, 1.00f);
        if (_curvePanelBg != null)
        {
            var c = NativeUguiFactory.ColPanelBg;
            c.a = opacity;
            _curvePanelBg.color = c;
        }
        if (_collapsedEarBg != null)
        {
            var c = NativeUguiFactory.ColPanelBg;
            c.a = Mathf.Clamp(opacity, 0.45f, 0.98f);
            _collapsedEarBg.color = c;
        }
        if (_stashDigestBg != null)
        {
            var c = NativeUguiFactory.ColPanelBg;
            c.a = opacity;
            _stashDigestBg.color = c;
        }
        for (int i = 0; i < _monsterBadges.Length; i++)
        {
            if (_monsterBadges[i]?.Bg != null)
            {
                var c = NativeUguiFactory.ColPanelBg;
                c.a = Mathf.Clamp(opacity, 0.55f, 0.98f);
                _monsterBadges[i].Bg.color = c;
            }
        }

        // 字号档位缩放（0=紧凑 / 1=标准 / 2=大字）
        float fs = AdvisorHudCore.GetFontScale(BazaarLauncherPlugin.AdvisorFontSizeMode?.Value ?? 1);
        if (_curveHeaderTitleText != null) _curveHeaderTitleText.fontSize = Mathf.Round(13.5f * fs);
        if (_curveHeaderMetaText != null) _curveHeaderMetaText.fontSize = Mathf.Round(11.5f * fs);
        if (_curveKpiDmgText != null) _curveKpiDmgText.fontSize = Mathf.Round(12f * fs);
        if (_curveKpiDefText != null) _curveKpiDefText.fontSize = Mathf.Round(12f * fs);
        if (_curveKpiKillText != null) _curveKpiKillText.fontSize = Mathf.Round(12f * fs);
        if (_curveKpiTargetText != null) _curveKpiTargetText.fontSize = Mathf.Round(11f * fs);
        if (_controlStatsText != null) _controlStatsText.fontSize = Mathf.Round(11f * fs);
        if (_previewBannerTitleText != null) _previewBannerTitleText.fontSize = Mathf.Round(11.5f * fs);
        if (_previewBannerDetailText != null) _previewBannerDetailText.fontSize = Mathf.Round(11f * fs);
        if (_collapsedPreviewStripText != null) _collapsedPreviewStripText.fontSize = Mathf.Round(12f * fs);
        if (_stashDigestTitleText != null) _stashDigestTitleText.fontSize = Mathf.Round(12.5f * fs);
        for (int i = 0; i < _stashDigestRows.Length; i++)
        {
            if (_stashDigestRows[i]?.Text != null) _stashDigestRows[i].Text.fontSize = Mathf.Round(11.5f * fs);
        }
        for (int i = 0; i < _monsterBadges.Length; i++)
        {
            if (_monsterBadges[i]?.HeadlineText != null) _monsterBadges[i].HeadlineText.fontSize = Mathf.Round(13.5f * fs);
            if (_monsterBadges[i]?.SublineText != null) _monsterBadges[i].SublineText.fontSize = Mathf.Round(10.5f * fs);
        }

        // 快捷键耳标文案
        string hk = BazaarLauncherPlugin.AdvisorToggleHotkey?.Value;
        string hkTag = string.IsNullOrWhiteSpace(hk) || string.Equals(hk, "None", StringComparison.OrdinalIgnoreCase)
            ? ""
            : $"\n[{hk.Trim()}]";
        if (_collapsedEarTitleText != null) _collapsedEarTitleText.text = "军师" + hkTag;

        // 曲线轴与时间窗热同步
        if (_curveGraphic != null)
        {
            _curveGraphic.LogScale = GetConfiguredLogScale();
            _curveGraphic.WindowSeconds = GetConfiguredWindowSeconds();
        }

        ApplyCurvePanelOffsetsToRects();
        RefreshChartControlsAndAxisLabels();
        if (force)
        {
            _stateDirty = true;
            _previewDirty = true;
        }
    }

    private Vector2 GetCurvePanelOffset()
    {
        return new Vector2(
            BazaarLauncherPlugin.AdvisorCurvePanelOffsetX?.Value ?? 0f,
            BazaarLauncherPlugin.AdvisorCurvePanelOffsetY?.Value ?? 0f);
    }

    private void SetCurvePanelOffset(Vector2 off, bool save)
    {
        if (BazaarLauncherPlugin.AdvisorCurvePanelOffsetX != null) BazaarLauncherPlugin.AdvisorCurvePanelOffsetX.Value = off.x;
        if (BazaarLauncherPlugin.AdvisorCurvePanelOffsetY != null) BazaarLauncherPlugin.AdvisorCurvePanelOffsetY.Value = off.y;
        ApplyCurvePanelOffsetsToRects();
        if (save) BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
    }

    private void ApplyCurvePanelOffsetsToRects()
    {
        Vector2 off = GetCurvePanelOffset();
        if (_collapsedEarRt != null)
        {
            _collapsedEarRt.anchoredPosition = new Vector2(Mathf.Clamp(8f + off.x, 2f, 1600f), Mathf.Clamp(60f + off.y, -420f, 420f));
        }
        if (_collapsedPreviewStripRt != null && _collapsedEarRt != null)
        {
            _collapsedPreviewStripRt.anchoredPosition = new Vector2(_collapsedEarRt.anchoredPosition.x + 60f, _collapsedEarRt.anchoredPosition.y);
        }
        if (_curvePanelRt != null)
        {
            _curvePanelRt.anchoredPosition = new Vector2(Mathf.Clamp(10f + off.x, 4f, 1520f), Mathf.Clamp(40f + off.y, -360f, 360f));
        }
    }

    private void ToggleCurvePanelExpanded()
    {
        _curvePanelExpanded = !_curvePanelExpanded;
        UpdateCurvePanelVisibility();
        ApplyActivePreviewToUi();
    }

    private void UpdateCurvePanelVisibility()
    {
        bool show = _wasInRun && IsHudMasterEnabled() && IsCurvePanelFeatureEnabled();
        if (_collapsedEarGo != null)
        {
            bool earVis = show && !_curvePanelExpanded;
            if (_collapsedEarGo.activeSelf != earVis) _collapsedEarGo.SetActive(earVis);
        }
        if (_curvePanelGo != null)
        {
            bool panelVis = show && _curvePanelExpanded;
            if (_curvePanelGo.activeSelf != panelVis) _curvePanelGo.SetActive(panelVis);
        }
        if (_collapsedPreviewStripGo != null)
        {
            bool stripVis = show && !_curvePanelExpanded && _activePreview != null && IsHoverPreviewFeatureEnabled();
            if (_collapsedPreviewStripGo.activeSelf != stripVis) _collapsedPreviewStripGo.SetActive(stripVis);
        }

        // 更新 SSE 实时连接指示灯（仅颜色变化时赋值，避免每帧标脏 Graphic）
        Color dotCol = _sseConnected
            ? NativeUguiFactory.ColEmeraldText
            : (_latestState != null ? NativeUguiFactory.ColGold : NativeUguiFactory.ColMuted);
        if (_curveSseDot != null && _curveSseDot.color != dotCol) _curveSseDot.color = dotCol;
        if (_collapsedEarDot != null && _collapsedEarDot.color != dotCol) _collapsedEarDot.color = dotCol;
    }

    private void SetAllHudVisibility(bool visible)
    {
        if (_collapsedEarGo != null && _collapsedEarGo.activeSelf != visible) _collapsedEarGo.SetActive(visible);
        if (_collapsedPreviewStripGo != null && _collapsedPreviewStripGo.activeSelf) _collapsedPreviewStripGo.SetActive(false);
        if (_curvePanelGo != null && _curvePanelGo.activeSelf != visible) _curvePanelGo.SetActive(visible);
        if (_stashDigestGo != null && _stashDigestGo.activeSelf != visible) _stashDigestGo.SetActive(visible);
        for (int i = 0; i < _monsterBadges.Length; i++)
        {
            if (_monsterBadges[i]?.Root != null && _monsterBadges[i].Root.activeSelf != visible)
            {
                _monsterBadges[i].Root.SetActive(visible);
            }
        }
    }

    private void ApplyLatestStateToUi()
    {
        var st = _latestState;
        int winSec = GetConfiguredWindowSeconds();

        if (st == null || !st.HasActiveRun)
        {
            if (_curveHeaderMetaText != null) _curveHeaderMetaText.text = "等待同步...";
            if (_collapsedEarSubText != null) _collapsedEarSubText.text = "—";
            _curveGraphic?.ClearAll();
            RefreshStashDigestRows(null);
            return;
        }

        if (_curveHeaderMetaText != null)
        {
            string heroPart = string.IsNullOrWhiteSpace(st.Hero) ? "" : (st.Hero + " · ");
            _curveHeaderMetaText.text = $"{heroPart}D{st.Day} H{st.Hour}";
        }

        var board = st.Board;
        if (board != null)
        {
            float dmgAtWin = board.TotalDamageCurve != null && board.TotalDamageCurve.Length > 0
                ? AdvisorHudCore.SampleCurveAtSeconds(board.TotalDamageCurve, board.StepMs, winSec)
                : board.TotalDamage;
            float defAtWin = board.TotalDefenseCurve != null && board.TotalDefenseCurve.Length > 0
                ? AdvisorHudCore.SampleCurveAtSeconds(board.TotalDefenseCurve, board.StepMs, winSec)
                : board.TotalDefense;

            if (_curveKpiDmgText != null) _curveKpiDmgText.text = $"总伤 {AdvisorHudCore.FormatCompactNumber(dmgAtWin)}";
            if (_curveKpiDefText != null) _curveKpiDefText.text = $"总防 {AdvisorHudCore.FormatCompactNumber(defAtWin)}";
            if (_curveKpiKillText != null)
            {
                _curveKpiKillText.text = board.KillTimeMs > 0
                    ? $"斩杀 {AdvisorHudCore.FormatSecondsShort(board.KillTimeMs)}"
                    : "斩杀 未达";
            }
            if (_curveKpiTargetText != null)
            {
                _curveKpiTargetText.text = st.TargetDummyHealth > 0 ? $"木桩 {st.TargetDummyHealth}" : "木桩 —";
            }
            if (_collapsedEarSubText != null)
            {
                _collapsedEarSubText.text = board.KillTimeMs > 0
                    ? AdvisorHudCore.FormatSecondsShort(board.KillTimeMs)
                    : AdvisorHudCore.FormatCompactNumber(dmgAtWin);
            }
            if (_controlStatsText != null)
            {
                _controlStatsText.text = AdvisorHudCore.FormatControlStats(board.Control);
            }

            _curveGraphic?.SetBoardCurves(
                board.StepMs,
                board.DirectDamageCurve,
                board.BurnDamageCurve,
                board.PoisonDamageCurve,
                board.TotalDamageCurve,
                board.ShieldCurve,
                board.HealthMaxGainCurve,
                board.EffectiveHealCurve,
                board.EffectiveRegenCurve,
                board.EffectiveLifestealCurve,
                board.TotalDefenseCurve,
                st.TargetDummyHealth,
                board.KillTimeMs);
        }
        else
        {
            _curveGraphic?.ClearAll();
            if (_collapsedEarSubText != null) _collapsedEarSubText.text = "—";
        }

        RefreshChartControlsAndAxisLabels();
        RefreshStashDigestRows(st.StashDigest);
    }

    private void ApplyActivePreviewToUi()
    {
        var prev = _activePreview;
        if (prev == null || !prev.Ok || !IsHoverPreviewFeatureEnabled())
        {
            _curveGraphic?.ClearPreview();
            if (_previewBannerGo != null && _previewBannerGo.activeSelf) _previewBannerGo.SetActive(false);
            if (_collapsedPreviewStripGo != null && _collapsedPreviewStripGo.activeSelf) _collapsedPreviewStripGo.SetActive(false);
            RefreshChartControlsAndAxisLabels();
            return;
        }

        _curveGraphic?.SetPreviewCurves(prev.PreviewTotalDamageCurve, prev.PreviewTotalDefenseCurve, prev.PreviewKillTimeMs);

        string name = string.IsNullOrWhiteSpace(prev.CandidateName) ? "候选预览" : prev.CandidateName;
        string dDmg = AdvisorHudCore.FormatSignedDelta(prev.DeltaDamage);
        string dDef = AdvisorHudCore.FormatSignedDelta(prev.DeltaDefense);
        string dKill = AdvisorHudCore.FormatSignedKillDelta(prev.DeltaKillTimeMs, prev.BaselineKillTimeMs, prev.PreviewKillTimeMs);

        if (_previewBannerTitleText != null)
        {
            _previewBannerTitleText.text = $"紫红预览 · {name}";
        }
        if (_previewBannerDetailText != null)
        {
            string line = $"伤害 {dDmg}  ·  防御 {dDef}  ·  {dKill}";
            if (!string.IsNullOrWhiteSpace(prev.Summary))
            {
                line += "\n" + prev.Summary.Trim();
            }
            _previewBannerDetailText.text = line;
        }
        if (_previewBannerGo != null && !_previewBannerGo.activeSelf)
        {
            _previewBannerGo.SetActive(true);
        }

        if (_collapsedPreviewStripText != null)
        {
            _collapsedPreviewStripText.text = $"<color=#EA80FC><b>{name}</b></color>\n伤 {dDmg} · 防 {dDef} · {dKill}";
        }

        UpdateCurvePanelVisibility();
        RefreshChartControlsAndAxisLabels();
    }

    private void RefreshChartControlsAndAxisLabels()
    {
        // 高亮模式与窗口芯片
        for (int i = 0; i < _modeChipBtns.Length; i++)
        {
            StyleChip(_modeChipBtns[i], (int)_chartMode == i);
        }

        int winSec = GetConfiguredWindowSeconds();
        for (int i = 0; i < _windowChipBtns.Length; i++)
        {
            StyleChip(_windowChipBtns[i], AdvisorHudCore.WindowPresets[i] == winSec);
        }

        bool logScale = GetConfiguredLogScale();
        StyleChip(_chipStackedBtn, _stackedAreaMode);
        StyleChip(_chipLogBtn, logScale);
        StyleChip(_chipBaselineBtn, _showBaseline);
        StyleChip(_chipKillLineBtn, _showKillLine);

        if (_curveGraphic != null)
        {
            float axisMax = _curveGraphic.AxisMax;
            float axisMid = VectorCurveMath.UnmapNormalizedY(0.5f, axisMax, logScale);
            if (_axisYTopText != null) _axisYTopText.text = AdvisorHudCore.FormatCompactNumber(axisMax);
            if (_axisYMidText != null) _axisYMidText.text = AdvisorHudCore.FormatCompactNumber(axisMid);
        }

        if (_axisXMidText != null) _axisXMidText.text = (winSec / 2).ToString(CultureInfo.InvariantCulture) + "s";
        if (_axisXMaxText != null) _axisXMaxText.text = winSec.ToString(CultureInfo.InvariantCulture) + "s";

        if (_curveLegendText != null)
        {
            string legend;
            if (_chartMode == CurveChartMode.Damage && _stackedAreaMode)
            {
                legend = "<color=#E85D4A>[直伤]</color> <color=#F59E0B>[灼烧]</color> <color=#4ADE80>[剧毒]</color>";
            }
            else if (_chartMode == CurveChartMode.Defense && _stackedAreaMode)
            {
                legend = "<color=#38BDF8>[护盾]</color> <color=#FBBF24>[上限]</color> <color=#34D399>[治疗]</color> <color=#A3E635>[再生]</color> <color=#FB7185>[吸血]</color>";
            }
            else
            {
                legend = "<color=#F46056>[伤害]</color> <color=#38BDF8>[防御]</color> <color=#EDC757>--木桩</color>";
            }

            if (_activePreview != null && _activePreview.Ok)
            {
                legend += " <color=#E040FB>[悬停预览]</color>";
            }
            _curveLegendText.text = legend;
        }
    }

    private static void StyleChip(NativeUguiFactory.ButtonHandle btn, bool active)
    {
        if (btn == null || btn.Button == null) return;
        NativeUguiFactory.ApplyButtonColors(
            btn.Button,
            active ? NativeUguiFactory.ColCustomPillBg : NativeUguiFactory.ColBtnNormal,
            active ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
        if (btn.Border != null)
        {
            btn.Border.color = active ? NativeUguiFactory.ColCustomPillBorder : NativeUguiFactory.ColGoldDim;
        }
        if (btn.Label != null)
        {
            btn.Label.color = active ? NativeUguiFactory.ColCustomPillText : NativeUguiFactory.ColCream;
        }
    }

    private void RefreshStashDigestRows(AdvisorStashDigestDto digest)
    {
        if (_stashDigestGo == null) return;
        if (digest == null || digest.Items == null || digest.Items.Count == 0)
        {
            for (int i = 0; i < _stashDigestRows.Length; i++)
            {
                if (_stashDigestRows[i]?.Root != null) _stashDigestRows[i].Root.SetActive(false);
            }
            return;
        }

        if (_stashDigestTitleText != null)
        {
            _stashDigestTitleText.text = digest.StashCount > 0
                ? $"背包实时摘要 ({digest.StashCount})"
                : "背包实时摘要";
        }

        int count = Math.Min(StashDigestMaxRows, digest.Items.Count);
        for (int i = 0; i < StashDigestMaxRows; i++)
        {
            var row = _stashDigestRows[i];
            if (row?.Root == null) continue;
            if (i >= count)
            {
                if (row.Root.activeSelf) row.Root.SetActive(false);
                continue;
            }

            var item = digest.Items[i];
            row.Text.text = AdvisorHudCore.FormatStashDigestLine(item);
            if (item.Highlight)
            {
                row.Bg.color = NativeUguiFactory.ColAmberBg;
                row.Border.color = NativeUguiFactory.ColGold;
                row.Text.color = NativeUguiFactory.ColCustomPillText;
            }
            else
            {
                row.Bg.color = NativeUguiFactory.ColSubCardBg;
                row.Border.color = new Color(0.70f, 0.56f, 0.20f, 0.35f);
                row.Text.color = NativeUguiFactory.ColCream;
            }
            if (!row.Root.activeSelf) row.Root.SetActive(true);
        }
    }

    // ── 世界坐标投影更新（野怪徽标 & 背包摘要条）────────────────────────────

    private void UpdateWorldAnchoredOverlays(bool storageOpen, bool inCombat, bool inPostCombat)
    {
        Camera cam = GetMainCameraSafe();
        bool storageMoving = ReadIsStorageMoving();

        // 1. 背包关闭实时摘要条（开背包或进战斗自动隐藏）
        var digest = _latestState?.StashDigest;
        bool showStash = IsStashDigestFeatureEnabled()
            && !storageOpen
            && !storageMoving
            && !inCombat
            && digest != null
            && digest.Items != null
            && digest.Items.Count > 0;

        if (_stashDigestGo != null)
        {
            if (_stashDigestGo.activeSelf != showStash) _stashDigestGo.SetActive(showStash);
            if (showStash && _stashDigestRt != null)
            {
                Vector2 baseAnchor = new Vector2(-600f, -350f);
                Transform stashTr = ReadPlayerStashAnchor();
                if (stashTr != null && cam != null && TryProjectWorldToCanvas(cam, stashTr.position, out Vector2 projected))
                {
                    baseAnchor = projected + new Vector2(0f, 76f);
                }

                float ox = BazaarLauncherPlugin.AdvisorStashDigestOffsetX?.Value ?? 0f;
                float oy = BazaarLauncherPlugin.AdvisorStashDigestOffsetY?.Value ?? 0f;
                Vector2 targetStashPos = ClampInsideCanvas(baseAnchor + new Vector2(ox, oy), 156f, 90f);
                if (!_hasStashAnchoredPos || (_lastStashAnchoredPos - targetStashPos).sqrMagnitude > AnchoredPosDiffThresholdSqr)
                {
                    _stashDigestRt.anchoredPosition = targetStashPos;
                    _lastStashAnchoredPos = targetStashPos;
                    _hasStashAnchoredPos = true;
                }
            }
        }

        // 2. 野怪三选一战前胜率徽标（开背包自动隐藏；战后保留冻结结果）
        var monsters = _latestState?.Monsters;
        bool showMonster = IsMonsterWinRateFeatureEnabled()
            && !storageOpen
            && !storageMoving
            && monsters != null
            && monsters.Count > 0;

        if (!showMonster)
        {
            HideAllMonsterBadges();
            return;
        }

        // 每 0.12s 轻量刷新活跃 EncounterController 列表（走 Data.CardAndSkillLookup / CardControllerToBoardTarget，零全场景扫描）
        if (Time.unscaledTime >= _nextAnchorScanTime)
        {
            _nextAnchorScanTime = Time.unscaledTime + 0.12f;
            RefreshEncounterAnchors();
        }

        float mOffX = BazaarLauncherPlugin.AdvisorMonsterBadgeOffsetX?.Value ?? 0f;
        float mOffY = BazaarLauncherPlugin.AdvisorMonsterBadgeOffsetY?.Value ?? 0f;

        int usedSlots = 0;

        // 优先为场上实际存在的野怪 EncounterController 投影徽标
        for (int eIdx = 0; eIdx < _encounterAnchorScratch.Count && usedSlots < MonsterBadgePoolSize; eIdx++)
        {
            var anchor = _encounterAnchorScratch[eIdx];
            if (anchor.Controller == null || !anchor.Controller.gameObject.activeInHierarchy) continue;

            AdvisorMonsterDto matched = FindMatchingMonster(monsters, anchor.InstanceId, anchor.TemplateId);
            if (matched == null) continue;

            if (cam == null || !TryProjectWorldToCanvas(cam, anchor.WorldAnchor, out Vector2 localPt)) continue;

            BindMonsterBadgeSlot(usedSlots, matched, ClampInsideCanvas(localPt + new Vector2(mOffX, mOffY + 72f), 100f, 48f));
            usedSlots++;
        }

        // 若处于战斗中/战后且存在 frozen 结果，但野怪头像已收起，则顶部居中浮于敌方立绘正上缘外展示冻结回顾条
        if (usedSlots == 0 && (inCombat || inPostCombat))
        {
            for (int mIdx = 0; mIdx < monsters.Count && usedSlots < MonsterBadgePoolSize; mIdx++)
            {
                var m = monsters[mIdx];
                if (m == null || !m.Frozen) continue;
                Vector2 topAnchor = new Vector2(0f, 484f) + new Vector2(mOffX, mOffY);
                BindMonsterBadgeSlot(usedSlots, m, ClampInsideCanvas(topAnchor, 100f, 48f));
                usedSlots++;
                break;
            }
        }

        for (int i = usedSlots; i < MonsterBadgePoolSize; i++)
        {
            if (_monsterBadges[i]?.Root != null && _monsterBadges[i].Root.activeSelf)
            {
                _monsterBadges[i].Root.SetActive(false);
            }
        }
    }

    private void HideAllMonsterBadges()
    {
        for (int i = 0; i < MonsterBadgePoolSize; i++)
        {
            if (_monsterBadges[i]?.Root != null && _monsterBadges[i].Root.activeSelf)
            {
                _monsterBadges[i].Root.SetActive(false);
            }
        }
    }

    private void BindMonsterBadgeSlot(int slotIdx, AdvisorMonsterDto monster, Vector2 anchoredPos)
    {
        var view = _monsterBadges[slotIdx];
        if (view == null || view.Root == null) return;

        // 坐标阈值 Diff（0.5px）：静止时跳过 anchoredPosition 写入，彻底消除每帧标脏 UGUI Canvas
        if (!view.HasAnchoredPos || (view.LastAnchoredPos - anchoredPos).sqrMagnitude > AnchoredPosDiffThresholdSqr)
        {
            view.Rect.anchoredPosition = anchoredPos;
            view.LastAnchoredPos = anchoredPos;
            view.HasAnchoredPos = true;
        }
        view.BoundInstanceId = monster.EncounterInstanceId;
        view.BoundSamples = monster.Samples;
        view.BoundFrozen = monster.Frozen;

        bool busy = false;
        if (_monsterMoreInFlightCount > 0 && !string.IsNullOrEmpty(monster.EncounterInstanceId))
        {
            lock (_asyncLock)
            {
                busy = _monsterMoreInFlight.Contains(monster.EncounterInstanceId);
            }
        }

        bool canMore = !monster.Frozen && monster.Samples < AdvisorHudCore.MaxMonsterSamples;
        bool needRedraw = !view.HasRenderedOnce
            || view.LastRenderedSamples != monster.Samples
            || view.LastRenderedWins != monster.Wins
            || view.LastRenderedLosses != monster.Losses
            || view.LastRenderedDraws != monster.Draws
            || view.LastRenderedFrozen != monster.Frozen
            || view.LastRenderedBusy != busy
            || !string.Equals(view.LastRenderedInstanceId, monster.EncounterInstanceId, StringComparison.Ordinal);

        if (needRedraw)
        {
            view.HasRenderedOnce = true;
            view.LastRenderedInstanceId = monster.EncounterInstanceId ?? string.Empty;
            view.LastRenderedSamples = monster.Samples;
            view.LastRenderedWins = monster.Wins;
            view.LastRenderedLosses = monster.Losses;
            view.LastRenderedDraws = monster.Draws;
            view.LastRenderedFrozen = monster.Frozen;
            view.LastRenderedBusy = busy;

            double pct = AdvisorHudCore.NormalizeWinRatePercent(monster.WinRate, monster.Wins, monster.Samples);
            Color rateColor = pct >= 65.0
                ? NativeUguiFactory.ColEmeraldText
                : (pct >= 45.0 ? NativeUguiFactory.ColGold : NativeUguiFactory.ColErrorText);

            view.HeadlineText.text = AdvisorHudCore.FormatMonsterBadgeHeadline(monster);
            view.HeadlineText.color = rateColor;
            view.SublineText.text = AdvisorHudCore.FormatMonsterBadgeSubline(monster);
            view.Border.color = monster.Frozen
                ? NativeUguiFactory.ColDefaultPillBorder
                : (pct >= 65.0 ? new Color(0.32f, 0.86f, 0.56f, 0.92f) : (pct >= 45.0 ? NativeUguiFactory.ColGold : NativeUguiFactory.ColDangerBorder));

            if (view.MoreBtn?.Root != null)
            {
                view.MoreBtn.Root.SetActive(canMore);
                if (canMore)
                {
                    view.MoreBtn.Button.interactable = !busy;
                    view.MoreBtn.Label.text = busy ? "..." : "+";
                }
            }
        }

        if (!view.Root.activeSelf) view.Root.SetActive(true);
    }

    private static AdvisorMonsterDto FindMatchingMonster(List<AdvisorMonsterDto> monsters, string instanceId, string templateId)
    {
        if (monsters == null || monsters.Count == 0) return null;
        if (!string.IsNullOrEmpty(instanceId))
        {
            for (int i = 0; i < monsters.Count; i++)
            {
                var m = monsters[i];
                if (m != null && string.Equals(m.EncounterInstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
                {
                    return m;
                }
            }
        }
        if (!string.IsNullOrEmpty(templateId))
        {
            for (int i = 0; i < monsters.Count; i++)
            {
                var m = monsters[i];
                if (m != null && string.Equals(m.TemplateId, templateId, StringComparison.OrdinalIgnoreCase))
                {
                    return m;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 优先通过 TheBazaar.Data.CardAndSkillLookup 与 CardControllerToBoardTarget 采集场上 CombatEncounter 控制器（零全场景扫描）。
    /// </summary>
    private void RefreshEncounterAnchors()
    {
        _encounterAnchorScratch.Clear();
        _encounterSeenScratch.Clear();

        try
        {
            object lookup = _dataCardAndSkillLookupProp?.GetValue(null);
            if (lookup != null && _lookupCardCtrlDictProp?.GetValue(lookup) is IDictionary dict)
            {
                foreach (DictionaryEntry kv in dict)
                {
                    TryCollectEncounterController(kv.Value, kv.Key);
                }
            }

            if (_dataCardCtrlToBoardTargetProp?.GetValue(null) is IDictionary map)
            {
                foreach (DictionaryEntry kv in map)
                {
                    TryCollectEncounterController(kv.Key, null);
                }
            }

            object curEnc = _dataCurrentEncounterCtrlProp?.GetValue(null);
            if (curEnc != null)
            {
                TryCollectEncounterController(curEnc, null);
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CombatAdvisorHud.RefreshEncounterAnchors", ex);
        }
    }

    private void TryCollectEncounterController(object ctrlObj, object fallbackCardObj)
    {
        if (ctrlObj is not Component comp || comp == null || !comp.gameObject.activeInHierarchy) return;
        if (_encounterCtrlType != null && !_encounterCtrlType.IsInstanceOfType(comp)) return;

        int instId = comp.GetInstanceID();
        if (!_encounterSeenScratch.Add(instId)) return;

        object cardData = ReadCardControllerCardData(ctrlObj) ?? fallbackCardObj;
        if (cardData == null) return;

        object typeVal = GameInspector.GetMember(cardData, "Type");
        bool isCombatEnc = (typeVal is ECardType ct && ct == ECardType.CombatEncounter)
            || string.Equals(typeVal?.ToString(), "CombatEncounter", StringComparison.OrdinalIgnoreCase);
        if (!isCombatEnc) return;

        string cardInstanceId = GameInspector.GetMember(cardData, "InstanceId")?.ToString() ?? string.Empty;
        string cardTemplateId = GameInspector.GetMember(cardData, "TemplateId")?.ToString() ?? string.Empty;

        Vector3 worldPos = comp.transform.position + new Vector3(0f, 1.35f, 0f);
        try
        {
            if (_encounterPortraitField?.GetValue(comp) is SpriteRenderer sr && sr != null && sr.enabled)
            {
                var b = sr.bounds;
                if (b.size.y > 0.05f)
                {
                    worldPos = new Vector3(b.center.x, b.max.y + 0.12f, b.center.z);
                }
            }
        }
        catch { }

        _encounterAnchorScratch.Add(new EncounterAnchorEntry
        {
            Controller = comp,
            InstanceId = cardInstanceId,
            TemplateId = cardTemplateId,
            WorldAnchor = worldPos,
        });
    }

    private Camera GetMainCameraSafe()
    {
        if (_cachedMainCam != null && _cachedMainCam.isActiveAndEnabled) return _cachedMainCam;
        _cachedMainCam = Camera.main;
        return _cachedMainCam;
    }

    private bool TryProjectWorldToCanvas(Camera cam, Vector3 worldPos, out Vector2 canvasLocalPos)
    {
        canvasLocalPos = Vector2.zero;
        if (cam == null || _canvasRt == null) return false;
        Vector3 sp = cam.WorldToScreenPoint(worldPos);
        if (sp.z <= 0.1f) return false;
        return RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRt, new Vector2(sp.x, sp.y), null, out canvasLocalPos);
    }

    private Vector2 ClampInsideCanvas(Vector2 pt, float padX, float padY)
    {
        if (_canvasRt == null) return pt;
        Rect r = _canvasRt.rect;
        float minX = r.xMin + padX;
        float maxX = r.xMax - padX;
        float minY = r.yMin + padY;
        float maxY = r.yMax - padY;
        return new Vector2(
            minX <= maxX ? Mathf.Clamp(pt.x, minX, maxX) : pt.x,
            minY <= maxY ? Mathf.Clamp(pt.y, minY, maxY) : pt.y);
    }

    // ── 原生游戏状态只读读取器与快捷键探测 ────────────────────────────────────

    private static bool IsHudMasterEnabled()
        => BazaarLauncherPlugin.AdvisorHudEnabled == null || BazaarLauncherPlugin.AdvisorHudEnabled.Value;

    private static bool IsMonsterWinRateFeatureEnabled()
        => BazaarLauncherPlugin.AdvisorShowMonsterWinRate == null || BazaarLauncherPlugin.AdvisorShowMonsterWinRate.Value;

    private static bool IsStashDigestFeatureEnabled()
        => BazaarLauncherPlugin.AdvisorShowStashDigest == null || BazaarLauncherPlugin.AdvisorShowStashDigest.Value;

    private static bool IsCurvePanelFeatureEnabled()
        => BazaarLauncherPlugin.AdvisorShowCurvePanel == null || BazaarLauncherPlugin.AdvisorShowCurvePanel.Value;

    private static bool IsHoverPreviewFeatureEnabled()
        => BazaarLauncherPlugin.AdvisorShowHoverPreviewCurve == null || BazaarLauncherPlugin.AdvisorShowHoverPreviewCurve.Value;

    private static bool IsTooltipTriggerChainFeatureEnabled()
        => BazaarLauncherPlugin.AdvisorShowTooltipTriggerChain == null || BazaarLauncherPlugin.AdvisorShowTooltipTriggerChain.Value;

    private static bool GetConfiguredLogScale()
        => BazaarLauncherPlugin.AdvisorCurveLogScale != null && BazaarLauncherPlugin.AdvisorCurveLogScale.Value;

    private static int GetConfiguredWindowSeconds()
        => AdvisorHudCore.SanitizeWindowSeconds(BazaarLauncherPlugin.AdvisorCurveWindowSeconds?.Value ?? 30);

    private static bool IsInActiveRun()
    {
        try
        {
            if (!GameInspector.IsActiveInRunState(GameInspector.GetActiveSceneName(), GameInspector.GetAppStateName()))
            {
                return false;
            }
            return GameInspector.GetDataRun() != null && GameInspector.GetDataCurrentState() != null;
        }
        catch { return false; }
    }

    // ── GameDriver 零开销诊断与实机验收控制接口 ───────────────────────────────

    internal static bool SetCurvePanelExpandedFromDriver(bool expanded)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive) return false;

        void Apply()
        {
            inst._curvePanelExpanded = expanded;
            inst.UpdateCurvePanelVisibility();
            inst.ApplyActivePreviewToUi();
        }

        if (MainThreadDispatcher.IsOnMainThread) Apply();
        else MainThreadDispatcher.Enqueue(Apply);
        return true;
    }

    internal static bool TriggerHoverPreviewFromDriver(string instanceId, string candidateType)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive || !inst._wasInRun) return false;

        var st = inst._latestState;
        string resolvedId = instanceId?.Trim() ?? string.Empty;
        string resolvedType = candidateType?.Trim() ?? string.Empty;

        if (st?.Candidates != null && st.Candidates.Count > 0)
        {
            if (string.IsNullOrEmpty(resolvedId))
            {
                var first = st.Candidates[0];
                if (first != null)
                {
                    resolvedId = first.InstanceId ?? string.Empty;
                    if (string.IsNullOrEmpty(resolvedType)) resolvedType = first.CandidateType ?? string.Empty;
                }
            }
            else if (string.IsNullOrEmpty(resolvedType))
            {
                for (int i = 0; i < st.Candidates.Count; i++)
                {
                    var c = st.Candidates[i];
                    if (c != null && string.Equals(c.InstanceId, resolvedId, StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedType = c.CandidateType ?? string.Empty;
                        break;
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(resolvedId)) return false;
        if (string.IsNullOrWhiteSpace(resolvedType)) resolvedType = "shop";

        long nowMs = NowMonotonicMs();
        inst._hoverSm.Clear();
        inst._hoverSm.OnHoverEnter(resolvedId, resolvedType, string.Empty, -1, nowMs - HoverPreviewStateMachine.DefaultDebounceMs);
        inst.CancelPreviewRequestAndClear();

        int horizonSec = GetConfiguredWindowSeconds();
        if (inst._hoverSm.PollShouldDispatch(nowMs, horizonSec,
            out string cid, out string ctype, out string tid, out int tsocket))
        {
            inst.DispatchHoverPreviewAsync(cid, ctype, tid, tsocket, horizonSec);
            return true;
        }
        return false;
    }

    internal static bool ClearHoverPreviewFromDriver()
    {
        var inst = Instance;
        if (inst == null) return false;

        inst._hoverSm.Clear();
        inst.CancelPreviewRequestAndClear();
        if (MainThreadDispatcher.IsOnMainThread) inst.ApplyActivePreviewToUi();
        else MainThreadDispatcher.Enqueue(inst.ApplyActivePreviewToUi);
        return true;
    }

    internal static object GetDriverSnapshot()
    {
        var inst = Instance;
        int monsterBadgeCount = 0;
        bool tooltipFooterVisible = false;

        if (inst != null)
        {
            for (int i = 0; i < inst._monsterBadges.Length; i++)
            {
                if (inst._monsterBadges[i]?.Root != null && inst._monsterBadges[i].Root.activeInHierarchy)
                {
                    monsterBadgeCount++;
                }
            }

            foreach (var kv in inst._tooltipFooters)
            {
                if (kv.Value?.Root != null && kv.Value.Root.activeInHierarchy)
                {
                    tooltipFooterVisible = true;
                    break;
                }
            }
        }

        var prev = inst?._activePreview;
        string previewSummary = string.Empty;
        if (prev != null && prev.Ok)
        {
            if (!string.IsNullOrWhiteSpace(prev.Summary))
            {
                previewSummary = prev.Summary.Trim();
            }
            else
            {
                string cname = string.IsNullOrWhiteSpace(prev.CandidateName) ? prev.CandidateInstanceId : prev.CandidateName;
                previewSummary = $"{cname} 伤{AdvisorHudCore.FormatSignedDelta(prev.DeltaDamage)} 防{AdvisorHudCore.FormatSignedDelta(prev.DeltaDefense)}";
            }
        }

        return new Dictionary<string, object>
        {
            ["inRun"] = inst != null && inst._wasInRun,
            ["sseConnected"] = inst != null && inst._sseConnected,
            ["curvePanelExpanded"] = inst != null && inst._curvePanelExpanded,
            ["monsterBadgeCount"] = monsterBadgeCount,
            ["stashDigestVisible"] = inst?._stashDigestGo != null && inst._stashDigestGo.activeInHierarchy,
            ["stashDigestItemCount"] = inst?._latestState?.StashDigest?.Items?.Count ?? 0,
            ["activePreviewSummary"] = previewSummary,
            ["tooltipFooterVisible"] = tooltipFooterVisible,
        };
    }

    private static object ReadDataCurrentStateObj()
    {
        try
        {
            return _getDataCurrentState != null ? _getDataCurrentState() : _dataCurrentStateProp?.GetValue(null);
        }
        catch { return null; }
    }

    private static bool ReadIsStorageOpen()
    {
        try
        {
            if (_getDataIsStorageOpen != null) return _getDataIsStorageOpen();
            return _dataIsStorageOpenProp?.GetValue(null) is bool b && b;
        }
        catch { return false; }
    }

    private static bool ReadIsInCombat()
    {
        try
        {
            if (_getDataIsInCombat != null) return _getDataIsInCombat();
            return _dataIsInCombatProp?.GetValue(null) is bool b && b;
        }
        catch { return false; }
    }

    private static bool ReadIsInPostCombat()
    {
        try
        {
            if (_getDataIsInPostCombat != null) return _getDataIsInPostCombat();
            return _dataIsInPostCombatProp?.GetValue(null) is bool b && b;
        }
        catch { return false; }
    }

    private static bool ReadIsStorageMoving()
    {
        try
        {
            object bm = _getBoardMgrInstance != null ? _getBoardMgrInstance() : _boardMgrInstanceProp?.GetValue(null);
            if (bm == null || (bm is UnityEngine.Object uo && uo == null)) return false;
            if (_getBoardMgrStorageMoving != null) return _getBoardMgrStorageMoving(bm);
            return _boardMgrStorageMovingProp?.GetValue(bm) is bool b && b;
        }
        catch { return false; }
    }

    private static Transform ReadPlayerStashAnchor()
    {
        try
        {
            object bm = _getBoardMgrInstance != null ? _getBoardMgrInstance() : _boardMgrInstanceProp?.GetValue(null);
            if (bm == null || (bm is UnityEngine.Object uo && uo == null)) return null;
            if (_getBoardMgrPlayerStashAnchor != null) return _getBoardMgrPlayerStashAnchor(bm);
            return _boardMgrPlayerStashAnchorField?.GetValue(bm) as Transform;
        }
        catch { return null; }
    }

    private static bool IsAnyCardDragging()
    {
        try
        {
            if (_getCardAnyDragging != null) return _getCardAnyDragging();
            return _cardCtrlAnyDraggingProp?.GetValue(null) is bool b && b;
        }
        catch { return false; }
    }

    private static int ReadRunStateNameInt(object curState)
    {
        if (curState == null) return int.MinValue;
        try
        {
            Type stType = curState.GetType();
            if (!ReferenceEquals(stType, _cachedStateNameOwnerType))
            {
                _cachedStateNameOwnerType = stType;
                _getStateNameInt = CompileEnumOrIntMemberGetter(stType, "StateName");
            }
            if (_getStateNameInt != null) return _getStateNameInt(curState);
            object val = GameInspector.GetMember(curState, "StateName");
            return val != null ? val.GetHashCode() : int.MinValue;
        }
        catch
        {
            return int.MinValue;
        }
    }

    private static Func<object> CompileStaticObjectGetter(PropertyInfo prop)
    {
        if (prop == null || prop.GetMethod == null) return null;
        try
        {
            return Expression.Lambda<Func<object>>(Expression.Convert(Expression.Property(null, prop), typeof(object))).Compile();
        }
        catch { return null; }
    }

    private static Func<bool> CompileStaticBoolGetter(PropertyInfo prop)
    {
        if (prop == null || prop.GetMethod == null || prop.PropertyType != typeof(bool)) return null;
        try
        {
            return Expression.Lambda<Func<bool>>(Expression.Property(null, prop)).Compile();
        }
        catch { return null; }
    }

    private static Func<object, bool> CompileInstanceBoolGetter(Type declaringType, PropertyInfo prop)
    {
        if (declaringType == null || prop == null || prop.GetMethod == null || prop.PropertyType != typeof(bool)) return null;
        try
        {
            var p = Expression.Parameter(typeof(object), "inst");
            return Expression.Lambda<Func<object, bool>>(
                Expression.Property(Expression.Convert(p, declaringType), prop), p).Compile();
        }
        catch { return null; }
    }

    private static Func<object, T> CompileInstanceFieldGetter<T>(Type declaringType, FieldInfo field) where T : class
    {
        if (declaringType == null || field == null || !typeof(T).IsAssignableFrom(field.FieldType)) return null;
        try
        {
            var p = Expression.Parameter(typeof(object), "inst");
            Expression access = Expression.Field(Expression.Convert(p, declaringType), field);
            if (field.FieldType != typeof(T)) access = Expression.Convert(access, typeof(T));
            return Expression.Lambda<Func<object, T>>(access, p).Compile();
        }
        catch { return null; }
    }

    private static Func<object, int> CompileEnumOrIntMemberGetter(Type ownerType, string memberName)
    {
        if (ownerType == null) return null;
        try
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
            var p = Expression.Parameter(typeof(object), "inst");
            var cast = Expression.Convert(p, ownerType);
            var prop = ownerType.GetProperty(memberName, flags);
            if (prop != null && prop.GetMethod != null && (prop.PropertyType.IsEnum || prop.PropertyType == typeof(int)))
            {
                return Expression.Lambda<Func<object, int>>(
                    Expression.Convert(Expression.Property(cast, prop), typeof(int)), p).Compile();
            }
            var fld = ownerType.GetField(memberName, flags);
            if (fld != null && (fld.FieldType.IsEnum || fld.FieldType == typeof(int)))
            {
                return Expression.Lambda<Func<object, int>>(
                    Expression.Convert(Expression.Field(cast, fld), typeof(int)), p).Compile();
            }
        }
        catch { }
        return null;
    }

    private static object ReadCardControllerCardData(object ctrlObj)
    {
        try { return ctrlObj != null ? _cardCtrlCardDataProp?.GetValue(ctrlObj) : null; }
        catch { return null; }
    }

    private static object ReadSkillProxyCard(object proxyObj)
    {
        try { return proxyObj != null ? _skillProxyCardProp?.GetValue(proxyObj) : null; }
        catch { return null; }
    }

    private static object ReadTooltipCurrentCard(object tooltipCtrl)
    {
        try
        {
            object c = _tooltipCurrentCardProp?.GetValue(tooltipCtrl);
            if (c != null) return c;
            return _tooltipCurrentCardField?.GetValue(tooltipCtrl);
        }
        catch { return null; }
    }

    private static bool IsInstanceInCurrentSelectionSet(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        try
        {
            object curState = _dataCurrentStateProp?.GetValue(null);
            if (curState == null) return false;
            if (GameInspector.GetMember(curState, "SelectionSet") is IEnumerable sel)
            {
                foreach (object item in sel)
                {
                    if (item != null && string.Equals(item.ToString(), instanceId, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static int GetCachedHotkeyMode()
    {
        string raw = BazaarLauncherPlugin.AdvisorToggleHotkey?.Value;
        if (ReferenceEquals(raw, _cachedHotkeyRaw))
        {
            return _cachedHotkeyMode;
        }
        _cachedHotkeyRaw = raw;
        string trimmed = (raw ?? "F6").Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase))
        {
            _cachedHotkeyMode = 0;
        }
        else if (string.Equals(trimmed, "F7", StringComparison.OrdinalIgnoreCase))
        {
            _cachedHotkeyMode = 2;
        }
        else if (string.Equals(trimmed, "Tab", StringComparison.OrdinalIgnoreCase))
        {
            _cachedHotkeyMode = 3;
        }
        else
        {
            _cachedHotkeyMode = 1;
        }
        return _cachedHotkeyMode;
    }

    private static bool WasToggleHotkeyPressedThisFrame()
    {
        int mode = GetCachedHotkeyMode();
        if (mode == 0)
        {
            return false;
        }

        if (!_inputChecked)
        {
            _inputChecked = true;
            InitializeInputSystemDelegates();
        }

        bool pressed = false;
        bool handledByNewInput = false;
        if (_getKbCurrent != null && _getKeyPressedThisFrame != null)
        {
            try
            {
                object kb = _getKbCurrent();
                if (kb != null)
                {
                    object keyCtrl = mode == 2 ? _getF7Key?.Invoke(kb) : (mode == 3 ? _getTabKey?.Invoke(kb) : _getF6Key?.Invoke(kb));
                    if (keyCtrl != null)
                    {
                        handledByNewInput = true;
                        pressed = _getKeyPressedThisFrame(keyCtrl);
                    }
                }
            }
            catch { }
        }
        if (!handledByNewInput && !_legacyInputDisabled)
        {
            try
            {
                KeyCode kc = mode == 2 ? KeyCode.F7 : (mode == 3 ? KeyCode.Tab : KeyCode.F6);
                pressed = Input.GetKeyDown(kc);
            }
            catch (InvalidOperationException)
            {
                _legacyInputDisabled = true;
            }
            catch { }
        }

        if (!pressed)
        {
            return false;
        }

        // 仅在热键实际按下当帧检查输入框焦点，彻底消除每帧 2 次 GetComponent 开销
        var es = EventSystem.current;
        if (es != null && es.currentSelectedGameObject != null)
        {
            if (es.currentSelectedGameObject.GetComponent<TMP_InputField>() != null
                || es.currentSelectedGameObject.GetComponent<InputField>() != null)
            {
                return false;
            }
        }

        return true;
    }

    private static void InitializeInputSystemDelegates()
    {
        try
        {
            Type kbInputType = GameInspector.FindTypeSafe("UnityEngine.InputSystem.Keyboard");
            Type btnInputType = GameInspector.FindTypeSafe("UnityEngine.InputSystem.Controls.ButtonControl");
            if (kbInputType == null || btnInputType == null) return;

            var curProp = kbInputType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
            var f6Prop = kbInputType.GetProperty("f6Key", BindingFlags.Public | BindingFlags.Instance);
            var f7Prop = kbInputType.GetProperty("f7Key", BindingFlags.Public | BindingFlags.Instance);
            var tabProp = kbInputType.GetProperty("tabKey", BindingFlags.Public | BindingFlags.Instance);
            var pressedProp = btnInputType.GetProperty("wasPressedThisFrame", BindingFlags.Public | BindingFlags.Instance);
            if (curProp == null || f6Prop == null || pressedProp == null) return;

            _getKbCurrent = Expression.Lambda<Func<object>>(
                Expression.Convert(Expression.Property(null, curProp), typeof(object))).Compile();

            var pKb = Expression.Parameter(typeof(object), "kb");
            var castKb = Expression.Convert(pKb, kbInputType);
            _getF6Key = Expression.Lambda<Func<object, object>>(
                Expression.Convert(Expression.Property(castKb, f6Prop), typeof(object)), pKb).Compile();
            if (f7Prop != null)
            {
                _getF7Key = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Property(castKb, f7Prop), typeof(object)), pKb).Compile();
            }
            if (tabProp != null)
            {
                _getTabKey = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Property(castKb, tabProp), typeof(object)), pKb).Compile();
            }

            var pBtn = Expression.Parameter(typeof(object), "btn");
            _getKeyPressedThisFrame = Expression.Lambda<Func<object, bool>>(
                Expression.Property(Expression.Convert(pBtn, btnInputType), pressedProp), pBtn).Compile();
        }
        catch { }
    }
}
