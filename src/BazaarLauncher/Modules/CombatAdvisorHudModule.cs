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
using BazaarLauncher.Modules.DesktopR16;
using BazaarModSdk;
using BepInEx.Configuration;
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
    public double Damage15 = double.NaN;
    public double Damage30 = double.NaN;
    public double Damage45 = double.NaN;
    public double Defense15 = double.NaN;
    public double Defense30 = double.NaN;
    public double Defense45 = double.NaN;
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

internal sealed class AdvisorMonsterQuestPreviewDto
{
    public string CardInstanceId = string.Empty;
    public string CardTemplateId = string.Empty;
    public string CardName = string.Empty;
    public string QuestKey = string.Empty;
    public string QuestLabel = string.Empty;
    public double CompletionRatePct;
    public int CurrentValue;
    public int ProjectedValue;
    public int TargetValue;
    public bool LikelyCompletes;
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
    public List<AdvisorMonsterQuestPreviewDto> QuestPreviews = new();
}

internal sealed class AdvisorStashDigestDto
{
    public int StashCount;
    public bool IsPvePlanning;
    public bool IsPvpPlanning;
    public bool IsCombatPlanning;
    public bool HasHintsField;
    public List<AdvisorStashHintRowDto> Hints = new();
    public List<AdvisorStashDeployReminderDto> DeployReminders = new();
    public List<AdvisorStashCurrencyTrackerDto> CurrencyTrackers = new();
    public List<AdvisorStashDigestItemDto> Items = new();
}

internal sealed class AdvisorStashHintRowDto
{
    public string Kind = string.Empty;
    public string Tone = string.Empty;
    public string InstanceId = string.Empty;
    public string TemplateId = string.Empty;
    public string Name = string.Empty;
    public string Text = string.Empty;
    public string Detail = string.Empty;
    public bool Highlight;
    public bool IsValueBar;
    public int CurrentValue;
    public int MaxValue;
    public bool IsMax;
    public string Tier = string.Empty;
    public string ValueText = string.Empty;
}

internal sealed class AdvisorStashDeployReminderDto
{
    public string Kind = string.Empty;
    public string InstanceId = string.Empty;
    public string TemplateId = string.Empty;
    public string Name = string.Empty;
    public string Prompt = string.Empty;
    public string Reason = string.Empty;
    public string CombatScope = string.Empty;
    public bool ActiveNow;
}

internal sealed class AdvisorStashCurrencyTrackerDto
{
    public string Kind = string.Empty;
    public string InstanceId = string.Empty;
    public string TemplateId = string.Empty;
    public string Name = string.Empty;
    public string Label = string.Empty;
    public string Tier = string.Empty;
    public int CurrentValue;
    public int MaxValue;
    public bool IsMax;
    public string DisplayValue = string.Empty;
    public string Detail = string.Empty;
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

internal sealed class AdvisorCardEnchantmentEntryDto
{
    public string Type = string.Empty;
    public string NameZh = string.Empty;
    public string Summary = string.Empty;
}

internal sealed class AdvisorCardEnchantmentsDto
{
    public bool Ok;
    public string TemplateId = string.Empty;
    public string CardName = string.Empty;
    public string Tier = "Bronze";
    public List<AdvisorCardEnchantmentEntryDto> Enchantments = new();
}

internal sealed class AdvisorEncounterChoiceDto
{
    public string Title = string.Empty;
    public string Description = string.Empty;
}

internal sealed class AdvisorEncounterPreviewDto
{
    public bool Ok;
    public bool Supported;
    public string TemplateId = string.Empty;
    public string Title = string.Empty;
    public string Description = string.Empty;
    public List<string> Rules = new();
    public List<AdvisorEncounterChoiceDto> Choices = new();
    public int TotalChoices;
    public bool HasDynamicPool;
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
    public string ActionKind = string.Empty;
    public string ActionNote = string.Empty;
    public List<string> ReplacedCardNames = new();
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
    internal string HoveredCandidateType => _hoveredCandidateType;
    internal bool HasHover => !string.IsNullOrEmpty(_hoveredInstanceId);

    /// <summary>
    /// S029：背包开合边沿对称隔离清理（关背包清 <c>StashItem</c>，开背包清非 <c>StashItem</c> 商店/事件预览，防止未触发 OnPointerExit 时残留）。
    /// </summary>
    internal bool ClearIfStorageEdgeMismatch(bool storageOpen)
    {
        if (!HasHover) return false;
        bool isStash = string.Equals(_hoveredCandidateType, "StashItem", StringComparison.OrdinalIgnoreCase);
        bool mismatch = isStash ? !storageOpen : storageOpen;
        return mismatch && Clear();
    }

    internal bool OnHoverEnter(
        string instanceId,
        string candidateType,
        string targetInstanceId,
        int targetSocket,
        long nowMs)
    {
        R12.Enter(this, instanceId);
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
        if (abs >= 1_000_000_000f)
        {
            return sign + (abs / 1_000_000_000f).ToString(abs >= 100_000_000_000f ? "0" : "0.#", CultureInfo.InvariantCulture) + "B";
        }
        if (abs >= 100_000_000f)
        {
            return sign + (abs / 1_000_000f).ToString("0", CultureInfo.InvariantCulture) + "M";
        }
        if (abs >= 1_000_000f)
        {
            return sign + (abs / 1_000_000f).ToString("0.#", CultureInfo.InvariantCulture) + "M";
        }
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

    internal static bool HasLikelyCompletingQuest(AdvisorMonsterDto monster)
    {
        var list = monster?.QuestPreviews;
        if (list == null || list.Count == 0) return false;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] != null && list[i].LikelyCompletes) return true;
        }
        return false;
    }

    /// <summary>
    /// 极简单行野怪微胶囊文案（默认折叠态，面积缩减 >60%）：例如 "96% · 6s" 或 "96% · 6s · ⭐任务"。
    /// </summary>
    internal static string FormatMonsterCompactPillText(AdvisorMonsterDto monster, bool richText = true)
    {
        if (monster == null) return string.Empty;
        double pct = NormalizeWinRatePercent(monster.WinRate, monster.Wins, monster.Samples);
        string pctStr = Math.Round(pct).ToString("0", CultureInfo.InvariantCulture);
        string avgSec = FormatSecondsShort(monster.AvgDurationMs);
        var sb = new StringBuilder(48);
        sb.Append(pctStr).Append("% · ").Append(avgSec);
        if (monster.Frozen)
        {
            sb.Append(" 冻");
        }
        if (HasLikelyCompletingQuest(monster))
        {
            sb.Append(richText ? " · <color=#FCD34D>⭐任务</color>" : " · ⭐任务");
        }
        return sb.ToString();
    }

    /// <summary>
    /// 单条战斗任务卡完成预测行：例如 "⭐ 永恒火炬：94% 完成（预计 84/75）"。
    /// </summary>
    internal static string FormatMonsterQuestPreviewLine(AdvisorMonsterQuestPreviewDto quest)
    {
        if (quest == null) return string.Empty;
        string name = !string.IsNullOrWhiteSpace(quest.CardName)
            ? quest.CardName.Trim()
            : (!string.IsNullOrWhiteSpace(quest.QuestLabel) ? quest.QuestLabel.Trim() : quest.QuestKey);
        if (string.IsNullOrWhiteSpace(name)) name = "任务卡";

        int pct = (int)Math.Round(Math.Max(0.0, Math.Min(100.0, quest.CompletionRatePct)));
        string prefix = quest.LikelyCompletes ? "⭐ " : "• ";
        if (quest.TargetValue > 0)
        {
            return $"{prefix}{name}：{pct}% 完成（预计 {quest.ProjectedValue}/{quest.TargetValue}）";
        }
        if (!string.IsNullOrWhiteSpace(quest.QuestLabel)
            && !string.Equals(quest.QuestLabel.Trim(), name, StringComparison.Ordinal))
        {
            return $"{prefix}{name}：{pct}% 完成（{quest.QuestLabel.Trim()}）";
        }
        return $"{prefix}{name}：{pct}% 完成";
    }

    /// <summary>
    /// 野怪悬停/点击展开详版浮泡正文：胜负比、均时、余血、采样场数 + 每张未完成任务卡预览。
    /// </summary>
    internal static string FormatMonsterDetailPopoverText(AdvisorMonsterDto monster)
    {
        if (monster == null) return string.Empty;
        var sb = new StringBuilder(160);
        if (!string.IsNullOrWhiteSpace(monster.Name))
        {
            sb.Append("<b>").Append(monster.Name.Trim()).Append("</b>  ");
        }
        sb.Append(FormatMonsterBadgeHeadline(monster));
        sb.Append('\n').Append(FormatMonsterBadgeSubline(monster));
        if (monster.QuestPreviews != null && monster.QuestPreviews.Count > 0)
        {
            for (int i = 0; i < monster.QuestPreviews.Count; i++)
            {
                var q = monster.QuestPreviews[i];
                if (q == null) continue;
                string line = FormatMonsterQuestPreviewLine(q);
                if (string.IsNullOrEmpty(line)) continue;
                sb.Append('\n');
                if (q.LikelyCompletes)
                {
                    sb.Append("<color=#FCD34D>").Append(line).Append("</color>");
                }
                else
                {
                    sb.Append("<color=#D6CFC2>").Append(line).Append("</color>");
                }
            }
        }
        return sb.ToString();
    }

    internal static string ComputeMonsterQuestSignature(AdvisorMonsterDto monster)
    {
        var list = monster?.QuestPreviews;
        if (list == null || list.Count == 0) return string.Empty;
        var sb = new StringBuilder(list.Count * 24);
        for (int i = 0; i < list.Count; i++)
        {
            var q = list[i];
            if (q == null) continue;
            if (i > 0) sb.Append('|');
            sb.Append(q.CardInstanceId).Append(':').Append(q.QuestKey).Append(':')
                .Append((int)Math.Round(q.CompletionRatePct)).Append(':')
                .Append(q.ProjectedValue).Append('/').Append(q.TargetValue).Append(':')
                .Append(q.LikelyCompletes ? '1' : '0');
        }
        return sb.ToString();
    }

    internal static readonly float[] CombatSpeedSteps = ClientLifecycleDecisionMath.CombatSpeedSteps;

    // LKI 精准视觉配色（与服务端 #26 规范及安卓端保持一致）
    internal static readonly Color ColLkiCardBg = new(0.043f, 0.059f, 0.071f, 0.88f);       // #0B0F12 @ 88%
    internal static readonly Color ColLkiCardBorder = new(1f, 1f, 1f, 0.11f);
    internal static readonly Color ColLkiDotGold = new(1.00f, 0.780f, 0.318f, 1f);           // #FFC751
    internal static readonly Color ColLkiDotWarm = new(1.00f, 0.478f, 0.431f, 1f);           // #FF7A6E
    internal static readonly Color ColLkiBarTitle = new(0.929f, 0.941f, 0.937f, 1f);         // #EDF0EF
    internal static readonly Color ColLkiBarTrack = new(1f, 1f, 1f, 0.16f);
    internal static readonly Color ColLkiTierBronze = new(0.804f, 0.537f, 0.345f, 1f);       // #CD8958
    internal static readonly Color ColLkiTierSilver = new(0.769f, 0.827f, 0.902f, 1f);       // #C4D3E6
    internal static readonly Color ColLkiTierGold = new(0.949f, 0.788f, 0.361f, 1f);         // #F2C95C
    internal static readonly Color ColLkiTierDiamond = new(0.408f, 0.847f, 1.00f, 1f);       // #68D8FF
    internal static readonly Color ColLkiTierLegendary = new(1.00f, 0.420f, 0.302f, 1f);     // #FF6B4D

    internal static readonly Color ColCombatPanelBg = new(0.094f, 0.075f, 0.063f, 0.88f);    // #181310 @ 88%
    internal static readonly Color ColCombatPanelBorder = new(0.353f, 0.290f, 0.243f, 0.82f);// #5A4A3E
    internal static readonly Color ColCombatPanelDivider = new(1f, 1f, 1f, 0.14f);
    internal static readonly Color ColCombatTimerIdle = new(0.957f, 0.929f, 0.886f, 1f);     // #F4EDE2
    internal static readonly Color ColCombatTimerSandstorm = new(1.00f, 0.706f, 0.431f, 1f); // #FFB46E

    /// <summary>格式化战斗计时器为 LKI 等宽样式 M:SS.ff（如 0:00.00 / 0:33.80 / 1:05.25）。</summary>
    internal static string FormatCombatTimer(double elapsedSeconds)
    {
        if (double.IsNaN(elapsedSeconds) || double.IsInfinity(elapsedSeconds) || elapsedSeconds <= 0.0)
        {
            return "0:00.00";
        }
        long totalHundredths = (long)Math.Floor(elapsedSeconds * 100.0 + 1e-6);
        long minutes = totalHundredths / 6000L;
        long rem = totalHundredths % 6000L;
        long seconds = rem / 100L;
        long hundredths = rem % 100L;
        return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}.{2:00}", minutes, seconds, hundredths);
    }

    /// <summary>战斗控制栏倍速步进：0.5× → 1× → 2× → 3× → 4× → 5× → 0.5×。</summary>
    internal static float GetNextCombatSpeedStep(float currentSpeed)
        => ClientLifecycleDecisionMath.GetNextCombatSpeedStep(currentSpeed);

    internal static string FormatCombatSpeedLabel(float speed)
        => ClientLifecycleDecisionMath.FormatCombatSpeedLabel(speed);

    internal static AdvisorCardEnchantmentsDto ParseCardEnchantmentsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var root = JObject.Parse(json);
            var dto = new AdvisorCardEnchantmentsDto
            {
                Ok = ReadBool(root, "ok", "Ok"),
                TemplateId = ReadStr(root, "templateId", "TemplateId"),
                CardName = ReadStr(root, "cardName", "CardName"),
                Tier = ReadStr(root, "tier", "Tier"),
            };
            if ((root["enchantments"] ?? root["Enchantments"]) is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject item) continue;
                    string summary = ReadStr(item, "summary", "Summary");
                    if (string.IsNullOrWhiteSpace(summary)) continue;
                    dto.Enchantments.Add(new AdvisorCardEnchantmentEntryDto
                    {
                        Type = ReadStr(item, "type", "Type"),
                        NameZh = ReadStr(item, "nameZh", "NameZh"),
                        Summary = summary,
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

    internal static AdvisorEncounterPreviewDto ParseEncounterPreviewJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var root = JObject.Parse(json);
            var dto = new AdvisorEncounterPreviewDto
            {
                Ok = ReadBool(root, "ok", "Ok"),
                Supported = ReadBool(root, "supported", "Supported"),
                TemplateId = ReadStr(root, "templateId", "TemplateId"),
                Title = ReadStr(root, "title", "Title"),
                Description = ReadStr(root, "description", "Description"),
                TotalChoices = ReadInt(root, "totalChoices", "TotalChoices"),
                HasDynamicPool = ReadBool(root, "hasDynamicPool", "HasDynamicPool"),
            };

            if ((root["rules"] ?? root["Rules"]) is JArray rArr)
            {
                for (int i = 0; i < rArr.Count; i++)
                {
                    string rule = rArr[i]?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(rule))
                    {
                        dto.Rules.Add(rule);
                    }
                }
            }

            if ((root["choices"] ?? root["Choices"]) is JArray cArr)
            {
                for (int i = 0; i < cArr.Count; i++)
                {
                    if (cArr[i] is not JObject cObj) continue;
                    string title = ReadStr(cObj, "title", "Title").Trim();
                    string desc = ReadStr(cObj, "description", "Description").Trim();
                    if (title.Length == 0 && desc.Length == 0) continue;
                    dto.Choices.Add(new AdvisorEncounterChoiceDto
                    {
                        Title = title,
                        Description = desc,
                    });
                }
            }

            if (dto.TotalChoices < dto.Choices.Count)
            {
                dto.TotalChoices = dto.Choices.Count;
            }
            return dto;
        }
        catch
        {
            return null;
        }
    }

    internal static string FormatEnchantmentPreviewRichText(AdvisorCardEnchantmentsDto dto)
    {
        if (dto == null || dto.Enchantments == null || dto.Enchantments.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(dto.Enchantments.Count * 36);
        for (int i = 0; i < dto.Enchantments.Count; i++)
        {
            var e = dto.Enchantments[i];
            if (e == null || string.IsNullOrWhiteSpace(e.Summary)) continue;
            if (sb.Length > 0) sb.Append('\n');
            string hex = GetEnchantmentColorHex(e.Type);
            string label = string.IsNullOrWhiteSpace(e.NameZh) ? e.Type : e.NameZh;
            sb.Append("<color=").Append(hex).Append("><b>[").Append(label).Append("]</b></color> ");
            sb.Append(e.Summary.Trim());
        }
        return sb.ToString();
    }

    private static string GetEnchantmentColorHex(string enchType)
    {
        if (string.IsNullOrWhiteSpace(enchType)) return "#F2C95C";
        return enchType.Trim().ToLowerInvariant() switch
        {
            "fiery" => "#FF7849",
            "toxic" => "#5CE67A",
            "heavy" => "#D9A441",
            "icy" => "#7DD3FC",
            "turbo" => "#38BDF8",
            "shielded" => "#FDE047",
            "restorative" => "#34D399",
            "deadly" => "#FB7185",
            "shiny" => "#E879F9",
            "golden" => "#FBBF24",
            "obsidian" => "#C084FC",
            "radiant" => "#FEF08A",
            _ => "#F2C95C",
        };
    }

    internal static Color GetStashDotColor(string tone, string kind)
    {
        if (string.Equals(tone, "Warm", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "LeftEmpty", StringComparison.OrdinalIgnoreCase))
        {
            return ColLkiDotWarm;
        }
        return ColLkiDotGold;
    }

    internal static Color GetStashTierColor(string tier, bool isMax)
    {
        if (isMax) return ColLkiDotGold;
        if (string.IsNullOrWhiteSpace(tier)) return ColLkiTierSilver;
        string t = tier.Trim().ToLowerInvariant();
        if (t.Contains("bronze") || t.Contains("铜")) return ColLkiTierBronze;
        if (t.Contains("silver") || t.Contains("银")) return ColLkiTierSilver;
        if (t.Contains("gold") || t.Contains("金")) return ColLkiTierGold;
        if (t.Contains("diamond") || t.Contains("钻")) return ColLkiTierDiamond;
        if (t.Contains("legend") || t.Contains("传")) return ColLkiTierLegendary;
        return ColLkiTierSilver;
    }

    /// <summary>
    /// 解析最终左下角渲染行：
    /// 新版服务端下发了 hints 字段时严格以 hints 为准（空即隐藏，零噪音）；
    /// 仅当连接旧版未升级服务端（无 hints 字段）时，才从 deployReminders/currencyTrackers/items 过滤降级生成。
    /// </summary>
    internal static void ResolveEffectiveStashHints(AdvisorStashDigestDto digest, List<AdvisorStashHintRowDto> output)
    {
        output.Clear();
        if (digest == null) return;

        if (digest.HasHintsField)
        {
            if (digest.Hints != null)
            {
                for (int i = 0; i < digest.Hints.Count; i++)
                {
                    var h = digest.Hints[i];
                    if (h != null && (!string.IsNullOrWhiteSpace(h.Text) || !string.IsNullOrWhiteSpace(h.Name)))
                    {
                        output.Add(h);
                    }
                }
            }
            return;
        }

        // 兼容未包含 hints 但包含分层数组的中间版本
        if (digest.DeployReminders != null && digest.DeployReminders.Count > 0)
        {
            for (int i = 0; i < digest.DeployReminders.Count; i++)
            {
                var r = digest.DeployReminders[i];
                if (r == null || !r.ActiveNow) continue;
                string txt = !string.IsNullOrWhiteSpace(r.Prompt) ? r.Prompt : (r.Name + "不上场?");
                output.Add(new AdvisorStashHintRowDto
                {
                    Kind = "DeployReminder",
                    Tone = "Gold",
                    InstanceId = r.InstanceId,
                    TemplateId = r.TemplateId,
                    Name = r.Name,
                    Text = txt,
                    Detail = r.Reason,
                    Highlight = true,
                    IsValueBar = false,
                });
            }
        }
        if (digest.CurrencyTrackers != null && digest.CurrencyTrackers.Count > 0)
        {
            for (int i = 0; i < digest.CurrencyTrackers.Count; i++)
            {
                var c = digest.CurrencyTrackers[i];
                if (c == null) continue;
                output.Add(new AdvisorStashHintRowDto
                {
                    Kind = "ValueTracker",
                    Tone = "Tier",
                    InstanceId = c.InstanceId,
                    TemplateId = c.TemplateId,
                    Name = !string.IsNullOrWhiteSpace(c.Label) ? c.Label : c.Name,
                    Text = c.DisplayValue,
                    Detail = c.Detail,
                    Highlight = c.IsMax,
                    IsValueBar = true,
                    CurrentValue = c.CurrentValue,
                    MaxValue = c.MaxValue,
                    IsMax = c.IsMax,
                    Tier = c.Tier,
                    ValueText = !string.IsNullOrWhiteSpace(c.DisplayValue)
                        ? c.DisplayValue
                        : (c.MaxValue > 0 ? $"{c.CurrentValue} / {c.MaxValue}" : c.CurrentValue.ToString(CultureInfo.InvariantCulture)),
                });
            }
        }
        if (output.Count > 0) return;

        // 兜底兼容旧版服务端：主动滤除 Utility 泛噪音，仅保留高价值提示并去除 [估值] 前缀
        if (digest.Items == null || digest.Items.Count == 0) return;
        for (int i = 0; i < digest.Items.Count; i++)
        {
            var it = digest.Items[i];
            if (it == null) continue;
            string cat = (it.Category ?? string.Empty).Trim().ToLowerInvariant();
            if (cat.Contains("util") || cat.Contains("tool") || cat.Contains("econ") || cat.Contains("loot"))
            {
                continue;
            }
            string name = string.IsNullOrWhiteSpace(it.Name) ? string.Empty : it.Name.Trim();
            string badge = string.IsNullOrWhiteSpace(it.Badge) ? string.Empty : it.Badge.Trim();
            string text = string.IsNullOrEmpty(badge) ? name : (string.IsNullOrEmpty(name) ? badge : $"{name} {badge}");
            if (string.IsNullOrWhiteSpace(text)) continue;

            output.Add(new AdvisorStashHintRowDto
            {
                Kind = cat.Contains("parcel") ? "Delivery" : (cat.Contains("assembly") ? "AssemblyLine" : "DeployReminder"),
                Tone = "Gold",
                InstanceId = it.InstanceId,
                Name = name,
                Text = text,
                Detail = it.Detail,
                Highlight = it.Highlight,
                IsValueBar = false,
            });
        }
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
    /// 默认严格按 InstanceId 精确匹配（allowTemplateFallback = false），严禁把敌方/合成预览卡按模板名误标为己方卡。
    /// </summary>
    internal static string BuildTooltipTriggerSummary(
        AdvisorBoardDto board,
        string instanceId,
        string templateId,
        int windowSec,
        bool allowTemplateFallback = false)
    {
        string result = BuildTooltipTriggerSummaryCore(board, instanceId, templateId, windowSec, allowTemplateFallback);
        Desktop.ApplyTooltipTriggerSummaryOverride(board, instanceId, ref result);
        return result;
    }

    private static string BuildTooltipTriggerSummaryCore(
        AdvisorBoardDto board,
        string instanceId,
        string templateId,
        int windowSec,
        bool allowTemplateFallback = false)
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

        if (matched == null && allowTemplateFallback && !string.IsNullOrWhiteSpace(templateId))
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
            // 服务端摘要已自带单一窗口（如 "(30s) 首动3.0s · 5次" 或含 "0-30s"）时，绝不叠加第二窗口制造矛盾（#2552）
            if (raw.StartsWith("(", StringComparison.Ordinal) || raw.IndexOf("0-", StringComparison.Ordinal) >= 0)
            {
                return $"军师{raw}";
            }
            return $"军师({safeWin}s)：{raw}";
        }

        var sb = new StringBuilder(140);
        sb.Append("军师(").Append(safeWin).Append("s)：");
        if (matched.FirstCastMs >= 0)
        {
            sb.Append("首动").Append(FormatSecondsShort(matched.FirstCastMs)).Append(" · ");
        }
        sb.Append(matched.CastCount).Append("次");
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
                var hintsTok = sObj["hints"] ?? sObj["Hints"];
                var sd = new AdvisorStashDigestDto
                {
                    StashCount = ReadInt(sObj, "stashCount", "StashCount"),
                    IsPvePlanning = ReadBool(sObj, "isPvePlanning", "IsPvePlanning"),
                    IsPvpPlanning = ReadBool(sObj, "isPvpPlanning", "IsPvpPlanning"),
                    IsCombatPlanning = ReadBool(sObj, "isCombatPlanning", "IsCombatPlanning"),
                    HasHintsField = hintsTok is JArray,
                };
                if (hintsTok is JArray hArr)
                {
                    for (int i = 0; i < hArr.Count; i++)
                    {
                        if (hArr[i] is not JObject hObj) continue;
                        sd.Hints.Add(new AdvisorStashHintRowDto
                        {
                            Kind = ReadStr(hObj, "kind", "Kind"),
                            Tone = ReadStr(hObj, "tone", "Tone"),
                            InstanceId = ReadStr(hObj, "instanceId", "InstanceId"),
                            TemplateId = ReadStr(hObj, "templateId", "TemplateId"),
                            Name = ReadStr(hObj, "name", "Name"),
                            Text = ReadStr(hObj, "text", "Text"),
                            Detail = ReadStr(hObj, "detail", "Detail"),
                            Highlight = ReadBool(hObj, "highlight", "Highlight"),
                            IsValueBar = ReadBool(hObj, "isValueBar", "IsValueBar"),
                            CurrentValue = ReadInt(hObj, "currentValue", "CurrentValue"),
                            MaxValue = ReadInt(hObj, "maxValue", "MaxValue"),
                            IsMax = ReadBool(hObj, "isMax", "IsMax"),
                            Tier = ReadStr(hObj, "tier", "Tier"),
                            ValueText = ReadStr(hObj, "valueText", "ValueText"),
                        });
                    }
                }
                if ((sObj["deployReminders"] ?? sObj["DeployReminders"]) is JArray drArr)
                {
                    for (int i = 0; i < drArr.Count; i++)
                    {
                        if (drArr[i] is not JObject drObj) continue;
                        sd.DeployReminders.Add(new AdvisorStashDeployReminderDto
                        {
                            Kind = ReadStr(drObj, "kind", "Kind"),
                            InstanceId = ReadStr(drObj, "instanceId", "InstanceId"),
                            TemplateId = ReadStr(drObj, "templateId", "TemplateId"),
                            Name = ReadStr(drObj, "name", "Name"),
                            Prompt = ReadStr(drObj, "prompt", "Prompt"),
                            Reason = ReadStr(drObj, "reason", "Reason"),
                            CombatScope = ReadStr(drObj, "combatScope", "CombatScope"),
                            ActiveNow = ReadBool(drObj, "activeNow", "ActiveNow"),
                        });
                    }
                }
                if ((sObj["currencyTrackers"] ?? sObj["CurrencyTrackers"]) is JArray ctArr)
                {
                    for (int i = 0; i < ctArr.Count; i++)
                    {
                        if (ctArr[i] is not JObject ctObj) continue;
                        sd.CurrencyTrackers.Add(new AdvisorStashCurrencyTrackerDto
                        {
                            Kind = ReadStr(ctObj, "kind", "Kind"),
                            InstanceId = ReadStr(ctObj, "instanceId", "InstanceId"),
                            TemplateId = ReadStr(ctObj, "templateId", "TemplateId"),
                            Name = ReadStr(ctObj, "name", "Name"),
                            Label = ReadStr(ctObj, "label", "Label"),
                            Tier = ReadStr(ctObj, "tier", "Tier"),
                            CurrentValue = ReadInt(ctObj, "currentValue", "CurrentValue"),
                            MaxValue = ReadInt(ctObj, "maxValue", "MaxValue"),
                            IsMax = ReadBool(ctObj, "isMax", "IsMax"),
                            DisplayValue = ReadStr(ctObj, "displayValue", "DisplayValue"),
                            Detail = ReadStr(ctObj, "detail", "Detail"),
                        });
                    }
                }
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
                ActionKind = ReadStr(root, "actionKind", "ActionKind"),
                ActionNote = ReadStr(root, "actionNote", "ActionNote"),
                ReplacedCardNames = ReadStringList(root, "replacedCardNames", "ReplacedCardNames"),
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
                    Damage15 = ReadFloat(cObj, "damage15", "Damage15", float.NaN),
                    Damage30 = ReadFloat(cObj, "damage30", "Damage30", float.NaN),
                    Damage45 = ReadFloat(cObj, "damage45", "Damage45", float.NaN),
                    Defense15 = ReadFloat(cObj, "defense15", "Defense15", float.NaN),
                    Defense30 = ReadFloat(cObj, "defense30", "Defense30", float.NaN),
                    Defense45 = ReadFloat(cObj, "defense45", "Defense45", float.NaN),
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
        var dto = new AdvisorMonsterDto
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

        if ((mObj["questPreviews"] ?? mObj["QuestPreviews"]) is JArray qArr)
        {
            for (int i = 0; i < qArr.Count; i++)
            {
                if (qArr[i] is not JObject qObj) continue;
                dto.QuestPreviews.Add(new AdvisorMonsterQuestPreviewDto
                {
                    CardInstanceId = ReadStr(qObj, "cardInstanceId", "CardInstanceId"),
                    CardTemplateId = ReadStr(qObj, "cardTemplateId", "CardTemplateId"),
                    CardName = ReadStr(qObj, "cardName", "CardName"),
                    QuestKey = ReadStr(qObj, "questKey", "QuestKey"),
                    QuestLabel = ReadStr(qObj, "questLabel", "QuestLabel"),
                    CompletionRatePct = ReadDouble(qObj, "completionRatePct", "CompletionRatePct"),
                    CurrentValue = ReadInt(qObj, "currentValue", "CurrentValue"),
                    ProjectedValue = ReadInt(qObj, "projectedValue", "ProjectedValue"),
                    TargetValue = ReadInt(qObj, "targetValue", "TargetValue"),
                    LikelyCompletes = ReadBool(qObj, "likelyCompletes", "LikelyCompletes"),
                });
            }
        }

        return dto;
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

    private static List<string> ReadStringList(JObject o, string k1, string k2)
    {
        var list = new List<string>();
        if ((o[k1] ?? o[k2]) is not JArray arr || arr.Count == 0) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            string val = arr[i]?.ToString();
            if (!string.IsNullOrWhiteSpace(val))
            {
                list.Add(val.Trim());
            }
        }
        return list;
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
    internal int _previewRequestSeq;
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
    internal volatile AdvisorPreviewResponseDto _activePreview;
    private volatile bool _stateDirty;
    internal volatile bool _previewDirty;
    private readonly HashSet<string> _monsterMoreInFlight = new(StringComparer.OrdinalIgnoreCase);
    private volatile int _monsterMoreInFlightCount;
    internal readonly HoverPreviewStateMachine _hoverSm = new(HoverPreviewStateMachine.DefaultDebounceMs);

    // ── 实时场景/配置监测状态 ─────────────────────────────────────────────────
    internal bool _wasInRun;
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
    private static PropertyInfo _dataTooltipParentProp;

    private static PropertyInfo _cardCtrlCardDataProp;
    private static PropertyInfo _cardCtrlAnyDraggingProp;
    private static PropertyInfo _cardCtrlIsVisibleProp;
    private static Type _cardPreviewBaseType;

    internal static Type _encounterCtrlType;
    private static FieldInfo _encounterPortraitField;
    private static PropertyInfo _encounterIsHeroPortraitProp;

    private static PropertyInfo _boardMgrInstanceProp;
    private static PropertyInfo _boardMgrStorageMovingProp;
    private static FieldInfo _boardMgrPlayerStashAnchorField;

    private static PropertyInfo _lookupCardCtrlDictProp;

    private static Type _tooltipParentType;
    private static MethodInfo _tooltipParentHasLockedMethod;
    private static PropertyInfo _tooltipParentIsVisibleProp;
    private static PropertyInfo _tooltipParentIsDisplayedProp;
    private static FieldInfo _tooltipParentCardCtrlField;

    private static PropertyInfo _tooltipCurrentCardProp;
    private static PropertyInfo _tooltipCanvasContentRtProp;
    private static PropertyInfo _tooltipIsLockedProp;
    private static PropertyInfo _tooltipPrimaryCtrlProp;
    private static FieldInfo _tooltipCurrentCardField;
    private static FieldInfo _tooltipActiveParentField;
    private static FieldInfo _tooltipPassiveParentField;

    private static PropertyInfo _skillProxyCardProp;

    private static Type _gsmType;
    private static PropertyInfo _gsmInstanceProp;
    private static PropertyInfo _gsmGamePausedProp;
    private static MethodInfo _gsmPauseOrUnpauseMethod;

    private static Type _eventsType;
    private static FieldInfo _eventsCombatStartedField;
    private static FieldInfo _eventsCombatEndedField;
    private static FieldInfo _eventsCombatSimFrameField;
    private static MethodInfo _eventVoidAddListenerMethod;
    private static MethodInfo _eventVoidRemoveListenerMethod;
    private static MethodInfo _eventIntAddListenerMethod;
    private static MethodInfo _eventIntRemoveListenerMethod;

    // ── 热路径零装箱编译委托（避免每帧 PropertyInfo.GetValue 装箱 bool / 拼串）──
    private static Func<object> _getDataCurrentState;
    private static Func<bool> _getDataIsStorageOpen;
    private static Func<bool> _getDataIsInCombat;
    private static Func<bool> _getDataIsInPostCombat;
    private static Func<object> _getDataTooltipParent;
    private static Func<object, bool> _callTooltipParentHasLocked;
    private static Func<object, bool> _getTooltipParentIsVisible;
    private static Func<object, bool> _getTooltipParentIsDisplayed;
    private static Func<object, bool> _getTooltipIsLocked;
    private static Func<object, object> _getTooltipPrimaryCtrl;
    private static Func<bool> _getCardAnyDragging;
    private static Func<object> _getBoardMgrInstance;
    private static Func<object, bool> _getBoardMgrStorageMoving;
    private static Func<object, Transform> _getBoardMgrPlayerStashAnchor;
    private static Func<object> _getGsmInstance;
    private static Func<object, bool> _getGsmGamePaused;
    private static Action<object, bool> _callGsmPauseOrUnpause;
    private static Type _cachedStateNameOwnerType;
    private static Func<object, int> _getStateNameInt;
    private static Type _cachedOwnerCombatantType;
    private static Func<object, int> _getOwnerCombatantIdInt;

    // ── 右下角战斗控制栏惰性配置（复用 AdvisorHudEnabled.ConfigFile，不改动 BazaarLauncherPlugin.cs）──
    private static ConfigEntry<bool> _cfgShowCombatControlPanel;
    private static ConfigEntry<float> _cfgCombatControlOffsetX;
    private static ConfigEntry<float> _cfgCombatControlOffsetY;
    private static bool _combatControlConfigBound;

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
    private AdvisorHudTicker _tickerComp;
    private GameObject _uiRootGo;
    private Canvas _hudCanvas;
    private RectTransform _canvasRt;
    private Camera _cachedMainCam;

    // 1. 野怪胜率徽标池（最多 4 个，零 GC 复用）
    private const int MonsterBadgePoolSize = 4;
    private readonly MonsterBadgeView[] _monsterBadges = new MonsterBadgeView[MonsterBadgePoolSize];
    private readonly List<EncounterAnchorEntry> _encounterAnchorScratch = new(8);
    private readonly HashSet<int> _encounterSeenScratch = new();

    // 2. 背包关闭实时提醒胶囊（LKI 风格：最多 2 列 × 5 行，无标题无噪音，空即隐藏）
    private const int StashDigestRowsPerCol = 5;
    private const int StashDigestMaxCols = 2;
    private const int StashDigestMaxRows = StashDigestRowsPerCol * StashDigestMaxCols;
    private GameObject _stashDigestGo;
    private RectTransform _stashDigestRt;
    private Image _stashDigestBg;
    private readonly GameObject[] _stashDigestCols = new GameObject[StashDigestMaxCols];
    private readonly StashDigestRowView[] _stashDigestRows = new StashDigestRowView[StashDigestMaxRows];
    private readonly List<AdvisorStashHintRowDto> _effectiveStashHints = new(StashDigestMaxRows);
    private int _renderedStashHintCount;

    // 2.5 右下角常驻战斗计时与倍速/暂停控制栏（对齐 LKI 截图 1/2）
    private GameObject _combatControlGo;
    private RectTransform _combatControlRt;
    private Image _combatControlBg;
    private TextMeshProUGUI _combatTimerText;
    private Button _combatSpeedBtn;
    private TextMeshProUGUI _combatSpeedText;
    private Button _combatPauseBtn;
    private GameObject _combatPauseBarsGo;
    private Image _combatPauseBarLeft;
    private Image _combatPauseBarRight;
    private TextMeshProUGUI _combatResumeGlyphText;
    private bool _combatEventsSubscribed;
    private Action _onCombatStartedHandler;
    private Action _onCombatEndedHandler;
    private Action<int> _onCombatSimFrameHandler;
    private bool _combatClockRunning;
    private int _combatSimMs;
    private float _combatSubFrameSec;
    private double _combatFrozenSeconds;
    private long _lastRenderedTimerHundredths = -1L;
    private Color _lastRenderedTimerColor;
    private int _lastRenderedSpeedTenths = -1;
    private bool _lastRenderedPausedState;
    private bool _lastRenderedPauseInteractable;
    private bool _hasRenderedCombatControlOnce;
    private bool _userPausedViaControlPanel;
    private string _lastClockRunId = string.Empty;

    // 3. 左侧暗金曲线面板（折叠耳标 + 折叠态悬停差值条 + 展开态主卡片）
    private GameObject _collapsedEarGo;
    private RectTransform _collapsedEarRt;
    private Image _collapsedEarBg;
    private TextMeshProUGUI _collapsedEarTitleText;
    private TextMeshProUGUI _collapsedEarSubText;
    private Image _collapsedEarDot;

    internal GameObject _collapsedPreviewStripGo;
    private RectTransform _collapsedPreviewStripRt;
    internal TextMeshProUGUI _collapsedPreviewStripText;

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
    internal GameObject _previewBannerGo;
    internal TextMeshProUGUI _previewBannerTitleText;
    internal TextMeshProUGUI _previewBannerDetailText;
    private TextMeshProUGUI _controlStatsText;

    private readonly NativeUguiFactory.ButtonHandle[] _modeChipBtns = new NativeUguiFactory.ButtonHandle[3];
    private readonly NativeUguiFactory.ButtonHandle[] _windowChipBtns = new NativeUguiFactory.ButtonHandle[4];
    private NativeUguiFactory.ButtonHandle _chipStackedBtn;
    private NativeUguiFactory.ButtonHandle _chipLogBtn;
    private NativeUguiFactory.ButtonHandle _chipBaselineBtn;
    private NativeUguiFactory.ButtonHandle _chipKillLineBtn;
    private NativeUguiFactory.ButtonHandle _chipTooltipToggleBtn;
    private NativeUguiFactory.ButtonHandle _chipEnchantToggleBtn;

    // 4b. 全附魔一览抽屉（军师侧栏底部，零遮挡原版卡面；按 templateId|tier 缓存免重复请求）
    private bool _showEnchantmentDrawer = true;
    private readonly Dictionary<string, AdvisorCardEnchantmentsDto> _enchantmentCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _enchantmentInFlight = new(StringComparer.OrdinalIgnoreCase);
    private volatile AdvisorCardEnchantmentsDto _activeEnchantmentPreview;
    private volatile bool _enchantmentDirty;
    private string _lastEnchantmentQueryKey = string.Empty;
    private GameObject _enchantmentDrawerGo;
    private TextMeshProUGUI _enchantmentDrawerTitleText;
    private TextMeshProUGUI _enchantmentDrawerBodyText;

    // 4c. 右侧非战斗事件预览面板（按 templateId 内存缓存零延迟切换，自动避让右侧 F8/F5 贴边栏与右下战斗计时条）
    private readonly Dictionary<string, AdvisorEncounterPreviewDto> _encounterPreviewCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _encounterPreviewInFlight = new(StringComparer.OrdinalIgnoreCase);
    internal WeakReference<Component> _selectedEncounterRef;
    internal string _selectedEncounterTemplateId = string.Empty;
    private string _encounterDismissedTemplateId = string.Empty;
    internal bool _encounterCardHovered;
    internal bool _encounterPreviewPanelHovered;
    private float _encounterExitHideDeadline;
    internal volatile AdvisorEncounterPreviewDto _activeEncounterPreview;
    private volatile bool _encounterPreviewDirty;
    private string _lastRenderedEncounterPreviewKey = string.Empty;
    internal GameObject _encounterPreviewGo;
    internal RectTransform _encounterPreviewRt;
    private TextMeshProUGUI _encounterPreviewTitleText;
    private TextMeshProUGUI _encounterPreviewDescText;
    private TextMeshProUGUI _encounterPreviewRulesText;
    private TextMeshProUGUI _encounterPreviewChoicesHeaderText;
    internal NativeUguiFactory.ScrollViewHandle _encounterPreviewScroll;
    private LayoutElement _encounterPreviewScrollLayout;
    private TextMeshProUGUI _encounterPreviewFooterText;

    // 5. 原生 Tooltip 底部挂载行追踪（OnDisable 彻底销毁）
    private static int _inTooltipResetDepth;
    private static int _inTooltipFooterRefreshDepth;
    private const string TooltipFooterName = "BazaarAdvisorTooltipFooter";
    private readonly Dictionary<int, TooltipFooterEntry> _tooltipFooters = new();
    private readonly List<int> _deadTooltipKeysScratch = new(8);

    // ── 内部视图结构 ──────────────────────────────────────────────────────────

    private sealed class MonsterBadgePopoverTrigger : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler, IPointerClickHandler
    {
        internal Action<bool> OnHoverChanged;
        internal Action OnClicked;

        public void OnPointerEnter(PointerEventData eventData) => OnHoverChanged?.Invoke(true);
        public void OnPointerExit(PointerEventData eventData) => OnHoverChanged?.Invoke(false);
        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData != null && eventData.button != PointerEventData.InputButton.Left) return;
            OnClicked?.Invoke();
        }
        private void OnDisable() => OnHoverChanged?.Invoke(false);
    }

    private sealed class MonsterBadgeView
    {
        public GameObject Root;
        public RectTransform Rect;
        public Image Bg;
        public Image Border;
        public TextMeshProUGUI HeadlineText;
        public TextMeshProUGUI SublineText;
        public GameObject DetailPopoverGo;
        public RectTransform DetailPopoverRt;
        public NativeUguiFactory.ButtonHandle MoreBtn;
        public bool PillHovered;
        public bool PopoverHovered;
        public bool ClickPinned;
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
        public string LastRenderedQuestSig = string.Empty;

        public void SyncPopoverVisibility()
        {
            if (DetailPopoverGo == null) return;
            bool shouldShow = ClickPinned || PillHovered || PopoverHovered;
            if (DetailPopoverGo.activeSelf != shouldShow)
            {
                DetailPopoverGo.SetActive(shouldShow);
                if (shouldShow && DetailPopoverRt != null)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(DetailPopoverRt);
                }
            }
        }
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
        public GameObject DotContainer;
        public Image DotImage;
        public TextMeshProUGUI DotText;
        public GameObject BarContainer;
        public TextMeshProUGUI BarNameText;
        public TextMeshProUGUI BarValueText;
        public Image BarTrackBg;
        public Image BarFillImage;
        public RectTransform BarFillRt;
    }

    private sealed class TooltipFooterEntry
    {
        public GameObject Root;
        public RectTransform BoxRect;
        public TextMeshProUGUI Text;
        public RectTransform LayoutParent;
        public string LastText = string.Empty;
        public float LastFontSize = -1f;
    }

    /// <summary>轻量右键监听组件（用于倍速一键恢复 1× 或空闲态重置计时器）。</summary>
    private sealed class RightClickRelay : MonoBehaviour, IPointerClickHandler
    {
        internal Action OnRightClick;

        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData != null && eventData.button == PointerEventData.InputButton.Right)
            {
                OnRightClick?.Invoke();
            }
        }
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
        EnsureCombatControlConfigBound();
        ResolveReflectionHandles();
    }

    public void OnEnable()
    {
        _moduleActive = true;
        EnsureCombatControlConfigBound();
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
            SubscribeCombatClockEvents();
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

        MainThreadDispatcher.Enqueue(() =>
        {
            ReleaseUserCombatPauseIfNeeded();
            UnsubscribeCombatClockEvents();
            DestroyAllUiAndInjectedFooters();
        });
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
            _dataTooltipParentProp = dataType.GetProperty("TooltipParentComponent", anyStatic);

            _getDataCurrentState = CompileStaticObjectGetter(_dataCurrentStateProp);
            _getDataIsStorageOpen = CompileStaticBoolGetter(_dataIsStorageOpenProp);
            _getDataIsInCombat = CompileStaticBoolGetter(_dataIsInCombatProp);
            _getDataIsInPostCombat = CompileStaticBoolGetter(_dataIsInPostCombatProp);
            _getDataTooltipParent = CompileStaticObjectGetter(_dataTooltipParentProp);
        }

        Type cardCtrlType = GameInspector.FindTypeSafe("CardController");
        if (cardCtrlType != null)
        {
            _cardCtrlCardDataProp = cardCtrlType.GetProperty("CardData", anyInst);
            _cardCtrlAnyDraggingProp = cardCtrlType.GetProperty("IsAnyCardDragging", anyStatic);
            _cardCtrlIsVisibleProp = cardCtrlType.GetProperty("IsCardVisible", anyInst);
            _getCardAnyDragging = CompileStaticBoolGetter(_cardCtrlAnyDraggingProp);
        }

        _cardPreviewBaseType = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewBase");

        Type encounterCtrlType = GameInspector.FindTypeSafe("EncounterController");
        _encounterCtrlType = encounterCtrlType;
        if (encounterCtrlType != null)
        {
            _encounterPortraitField = encounterCtrlType.GetField("portrait", anyInst);
            _encounterIsHeroPortraitProp = encounterCtrlType.GetProperty("IsHeroPortrait", anyInst);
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

        Type tooltipParentType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.TooltipParentComponent");
        _tooltipParentType = tooltipParentType;
        if (tooltipParentType != null)
        {
            _tooltipParentHasLockedMethod = tooltipParentType.GetMethod("HasAnyLockedTooltipControllers", anyInst, null, Type.EmptyTypes, null);
            _callTooltipParentHasLocked = CompileInstanceNoArgBoolCall(tooltipParentType, _tooltipParentHasLockedMethod);
            _tooltipParentIsVisibleProp = tooltipParentType.GetProperty("IsPrimaryTooltipVisible", anyInst);
            _tooltipParentIsDisplayedProp = tooltipParentType.GetProperty("IsPrimaryTooltipDisplayed", anyInst);
            _tooltipParentCardCtrlField = tooltipParentType.GetField("_cardTooltipController", anyInst);
            _getTooltipParentIsVisible = CompileInstanceBoolGetter(tooltipParentType, _tooltipParentIsVisibleProp);
            _getTooltipParentIsDisplayed = CompileInstanceBoolGetter(tooltipParentType, _tooltipParentIsDisplayedProp);
        }

        Type tooltipCtrlType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.CardTooltipController");
        if (tooltipCtrlType != null)
        {
            _tooltipCurrentCardProp = tooltipCtrlType.GetProperty("CurrentCard", anyInst);
            _tooltipCanvasContentRtProp = tooltipCtrlType.GetProperty("CanvasContentRectTransform", anyInst);
            _tooltipIsLockedProp = tooltipCtrlType.GetProperty("IsLocked", anyInst);
            _tooltipPrimaryCtrlProp = tooltipCtrlType.GetProperty("PrimaryTooltipController", anyInst);
            _tooltipCurrentCardField = tooltipCtrlType.GetField("_currentCard", anyInst);
            _tooltipActiveParentField = tooltipCtrlType.GetField("activeTooltipParent", anyInst);
            _tooltipPassiveParentField = tooltipCtrlType.GetField("passiveEffectParent", anyInst);

            _getTooltipIsLocked = CompileInstanceBoolGetter(tooltipCtrlType, _tooltipIsLockedProp);
            _getTooltipPrimaryCtrl = CompileInstanceObjectGetter(tooltipCtrlType, _tooltipPrimaryCtrlProp);
        }

        Type skillProxyType = GameInspector.FindTypeSafe("TheBazaar.SkillProxyRenderer");
        if (skillProxyType != null)
        {
            _skillProxyCardProp = skillProxyType.GetProperty("Card", anyInst);
        }

        Type gsmType = GameInspector.FindTypeSafe("GameServiceManager");
        _gsmType = gsmType;
        if (gsmType != null)
        {
            _gsmInstanceProp = gsmType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            _gsmGamePausedProp = gsmType.GetProperty("GamePaused", anyInst);
            _gsmPauseOrUnpauseMethod = gsmType.GetMethod("PauseOrUnpauseGame", anyInst, null, new[] { typeof(bool) }, null);

            _getGsmInstance = CompileStaticObjectGetter(_gsmInstanceProp);
            _getGsmGamePaused = CompileInstanceBoolGetter(gsmType, _gsmGamePausedProp);
            _callGsmPauseOrUnpause = CompileInstanceOneBoolAction(gsmType, _gsmPauseOrUnpauseMethod);
        }

        Type eventsType = GameInspector.FindTypeSafe("TheBazaar.Events");
        _eventsType = eventsType;
        if (eventsType != null)
        {
            _eventsCombatStartedField = eventsType.GetField("CombatStarted", anyStatic);
            _eventsCombatEndedField = eventsType.GetField("CombatEnded", anyStatic);
            _eventsCombatSimFrameField = eventsType.GetField("CombatSimFrameAdvanced", anyStatic);

            if (_eventsCombatStartedField != null)
            {
                Type evVoidType = _eventsCombatStartedField.FieldType;
                _eventVoidAddListenerMethod = evVoidType.GetMethod("AddListener", anyInst, null, new[] { typeof(Action), typeof(MonoBehaviour) }, null);
                _eventVoidRemoveListenerMethod = evVoidType.GetMethod("RemoveListener", anyInst, null, new[] { typeof(Action) }, null);
            }
            if (_eventsCombatSimFrameField != null)
            {
                Type evIntType = _eventsCombatSimFrameField.FieldType;
                _eventIntAddListenerMethod = evIntType.GetMethod("AddListener", anyInst, null, new[] { typeof(Action<int>), typeof(MonoBehaviour) }, null);
                _eventIntRemoveListenerMethod = evIntType.GetMethod("RemoveListener", anyInst, null, new[] { typeof(Action<int>) }, null);
            }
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
        Desktop.Handle(1, __instance);
    }

    private static void OnTooltipRenderPostfix(object __instance)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive || __instance == null || _inTooltipResetDepth > 0) return;
        InvokeGuardedStatic(inst, "TooltipRender", __instance, s_onTooltipRefresh);
        Desktop.Handle(1, __instance);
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
        Desktop.Handle(2, __instance);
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
        R12.Tick(this);
        R12.Consume(this);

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
                lock (_asyncLock)
                {
                    _encounterPreviewCache.Clear();
                    _encounterPreviewInFlight.Clear();
                }
                ClearEncounterPreviewState();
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
        bool storageToggled = storageOpen != _lastStorageOpen;
        bool enteredCombatEdge = inCombat && !_lastInCombat;
        bool boolStateChanged = storageToggled
            || inCombat != _lastInCombat
            || inPostCombat != _lastInPostCombat;

        // S029：仅在背包开合/进战边沿清理失配预览（防止未触发 OnPointerExit 致关背包残留背包预览或开背包残留商店预览，0 新增轮询）
        if (enteredCombatEdge)
        {
            ClearEncounterPreviewState();
            if (_hoverSm.HasHover || _activePreview != null)
            {
                _hoverSm.Clear();
                CancelPreviewRequestAndClear();
            }
        }
        else if (storageToggled)
        {
            if (storageOpen) ClearEncounterPreviewState();
            var curPrev = _activePreview;
            bool activeIsStash = curPrev != null
                && string.Equals(curPrev.CandidateType, "StashItem", StringComparison.OrdinalIgnoreCase);
            bool activeMismatch = curPrev != null && (activeIsStash ? !storageOpen : storageOpen);
            bool hoverCleared = _hoverSm.ClearIfStorageEdgeMismatch(storageOpen);
            if (hoverCleared || activeMismatch)
            {
                CancelPreviewRequestAndClear();
            }
        }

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
        if (_enchantmentDirty)
        {
            _enchantmentDirty = false;
            ApplyActiveEnchantmentPreviewToUi();
        }
        if (_encounterPreviewDirty)
        {
            _encounterPreviewDirty = false;
            ApplyEncounterPreviewToUi();
        }

        // 10. 更新世界投影锚点（野怪徽标 & LKI 背包提醒）、右侧事件预览面板与右下角战斗计时/倍速/暂停控制栏
        bool tooltipLocked = HasAnyLockedTooltipControllersSafe();
        bool anyTooltipOpen = tooltipLocked || IsPrimaryTooltipOpenSafe();
        UpdateCurvePanelVisibility();
        UpdateWorldAnchoredOverlays(storageOpen, inCombat, inPostCombat, tooltipLocked, anyTooltipOpen);
        TickEncounterPreviewPanel(nowUnscaled, storageOpen, inCombat, inPostCombat, tooltipLocked);
        TickCombatControlPanel(inCombat, tooltipLocked);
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
        _lastClockRunId = string.Empty;
        ResetCombatClock();
        SubscribeCombatClockEvents();
        RestartSseSubscription();
        TriggerStatePollAsync();
    }

    private void OnExitedActiveRun()
    {
        ReleaseUserCombatPauseIfNeeded();
        lock (_asyncLock)
        {
            CancelAndDisposeCts(ref _sseCts);
            CancelAndDisposeCts(ref _previewCts);
            _monsterMoreInFlight.Clear();
            _monsterMoreInFlightCount = 0;
            _enchantmentInFlight.Clear();
            _encounterPreviewInFlight.Clear();
            _encounterPreviewCache.Clear();
        }
        _sseConnected = false;
        _latestState = null;
        _activePreview = null;
        _activeEnchantmentPreview = null;
        _enchantmentDirty = false;
        _lastEnchantmentQueryKey = string.Empty;
        _enchantmentCache.Clear();
        ClearEncounterPreviewState();
        _encounterDismissedTemplateId = string.Empty;
        _lastObservedStateObj = null;
        _lastObservedStateNameInt = int.MinValue;
        _hasStashAnchoredPos = false;
        _effectiveStashHints.Clear();
        _renderedStashHintCount = 0;
        _lastClockRunId = string.Empty;
        ResetCombatClock();
        _hoverSm.Clear();
        _curveGraphic?.ClearAll();
        HideAllTooltipFootersSafe();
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
        try
        {
            HandleCardHoverEnterCore(ctrlObj, isSkillProxy);
        }
        finally
        {
            Desktop.OnHostCardHoverEnter(ctrlObj, isSkillProxy);
        }
    }

    private void HandleCardHoverEnterCore(object ctrlObj, bool isSkillProxy)
    {
        if (!_wasInRun || !IsHudMasterEnabled()) return;
        if (ctrlObj is not Component ctrlComp || !ctrlComp || !ctrlComp.gameObject || !ctrlComp.gameObject.activeInHierarchy) return;
        if (_cardPreviewBaseType != null && _cardPreviewBaseType.IsInstanceOfType(ctrlComp)) return;

        // 非战斗事件预览采集（复用既有 CardController.OnPointerEnter 钩子，0 新增 Hook 冲突；选中其他卡立即隐藏）
        if (!isSkillProxy && _encounterCtrlType != null && _encounterCtrlType.IsInstanceOfType(ctrlComp))
        {
            HandleEncounterHoverEnter(ctrlComp);
        }
        else
        {
            ClearEncounterPreviewState();
        }

        if (!IsHoverPreviewFeatureEnabled()) return;
        if (IsAnyCardDragging() || HasAnyLockedTooltipControllersSafe()) return;

        object cardObj = isSkillProxy
            ? ReadSkillProxyCard(ctrlObj)
            : ReadCardControllerCardData(ctrlObj);
        if (cardObj == null) return;

        // 物品卡悬停即同步驱动军师侧栏全附魔一览（支持己方/商店/战利品/背包物品）
        if (!isSkillProxy)
        {
            TrackEnchantmentPreviewForCard(cardObj);
        }

        // 战斗期间不触发紫红替换预览
        if (ReadIsInCombat()) return;

        string instanceId = GameInspector.GetMember(cardObj, "InstanceId")?.ToString();
        if (string.IsNullOrWhiteSpace(instanceId)) return;

        string candidateType = null;
        string targetInstanceId = string.Empty;
        int targetSocket = -1;

        bool storageOpen = ReadIsStorageOpen();
        if (storageOpen)
        {
            // S029：打开背包时仅允许己方背包物品触发 StashItem 替换预览（拦截背后商店卡透传与场上 Hand 卡误触）
            if (isSkillProxy || !IsStrictlyPlayerStashItemCard(cardObj))
            {
                return;
            }
            candidateType = "StashItem";
        }
        else
        {
            // 1. 优先匹配服务端 /api/advisor/state 下发的权威候选列表（覆盖商店/技能/升级/附魔/事件）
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
                if (GameInspector.GetMember(cardObj, "Owner") != null)
                {
                    return;
                }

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
        }

        bool changed = _hoverSm.OnHoverEnter(instanceId, candidateType, targetInstanceId, targetSocket, NowMonotonicMs());
        if (changed)
        {
            R12.Switch(this);
        }
    }

    private void HandleCardHoverExit(object ctrlObj, bool isSkillProxy)
    {
        try
        {
            HandleCardHoverExitCore(ctrlObj, isSkillProxy);
        }
        finally
        {
            Desktop.OnHostCardHoverExit(ctrlObj);
        }
    }

    private void HandleCardHoverExitCore(object ctrlObj, bool isSkillProxy)
    {
        if (ctrlObj is not Component ctrlComp || !ctrlComp) return;
        if (!isSkillProxy && _encounterCtrlType != null && _encounterCtrlType.IsInstanceOfType(ctrlComp))
        {
            HandleEncounterHoverExit(ctrlComp);
        }

        object cardObj = isSkillProxy
            ? ReadSkillProxyCard(ctrlObj)
            : ReadCardControllerCardData(ctrlObj);
        string instanceId = cardObj != null ? GameInspector.GetMember(cardObj, "InstanceId")?.ToString() : string.Empty;

        if (R12.Exit(_hoverSm, instanceId))
        {
            CancelPreviewRequestAndClear();
        }
    }

    internal void CancelPreviewRequestAndClear()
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
                    R12.Publish(this, preview, reqSeq, candidateInstanceId);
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
    // Part 4: 原生 CardTooltipController 底部 0-X 秒触发链子行（能力 ⑤，#8 全链路加固）
    // ═════════════════════════════════════════════════════════════════════════

    private void RefreshTooltipTriggerFooter(object tooltipCtrlObj)
    {
        if (Desktop.IsActive) return;
        if (_inTooltipResetDepth > 0 || _inTooltipFooterRefreshDepth > 0) return;
        if (tooltipCtrlObj is not Component ctrlComp || !ctrlComp || !ctrlComp.gameObject || !ctrlComp.gameObject.activeInHierarchy)
        {
            return;
        }

        _inTooltipFooterRefreshDepth++;
        try
        {
            if (!IsHudMasterEnabled() || !IsTooltipTriggerChainFeatureEnabled() || !_wasInRun || !IsInActiveRun())
            {
                HideTooltipTriggerFooter(tooltipCtrlObj);
                return;
            }

            // #8 防护：绝不向次级 Tooltip（MonsterBoardTooltip 长按/点击查看敌方物品/技能）或锁定全屏查卡面板注入自定义子块
            if (IsSecondaryTooltipController(ctrlComp)
                || IsTooltipControllerLocked(ctrlComp)
                || HasAnyLockedTooltipControllersSafe())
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
            if (cardObj != null)
            {
                TrackEnchantmentPreviewForCard(cardObj);
            }
            if (cardObj == null || !IsStrictlyPlayerOwnedBoardCard(cardObj))
            {
                HideTooltipTriggerFooter(tooltipCtrlObj);
                return;
            }

            string instanceId = GameInspector.GetMember(cardObj, "InstanceId")?.ToString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(instanceId))
            {
                HideTooltipTriggerFooter(tooltipCtrlObj);
                return;
            }

            int windowSec = GetConfiguredWindowSeconds();
            // #8 防护：仅按 InstanceId 精确匹配己方场上卡，严禁按 TemplateId 回退误标敌方/预览卡
            string summary = AdvisorHudCore.BuildTooltipTriggerSummary(
                st.Board,
                instanceId,
                templateId: string.Empty,
                windowSec,
                allowTemplateFallback: false);
            if (string.IsNullOrWhiteSpace(summary))
            {
                HideTooltipTriggerFooter(tooltipCtrlObj);
                return;
            }

            var footer = GetOrCreateTooltipFooter(ctrlComp);
            if (footer == null || !footer.Root || !footer.Text) return;

            _ui.RefreshNativeAssetsIfNeeded();
            if (_ui.Font != null && footer.Text.font != _ui.Font)
            {
                footer.Text.font = _ui.Font;
            }

            float nativeFontSize = ResolveNativeTooltipFontSize(ctrlComp);
            float baseTooltipSize = Mathf.Clamp(nativeFontSize * 0.80f, 18f, 24f);
            int fontMode = BazaarLauncherPlugin.AdvisorFontSizeMode?.Value ?? 1;
            float adjustedSize = Mathf.Round(fontMode == 0
                ? Mathf.Clamp(baseTooltipSize - 2f, 16f, 24f)
                : (fontMode == 2 ? Mathf.Clamp(baseTooltipSize + 2f, 18f, 26f) : baseTooltipSize));

            bool changed = false;
            if (!Mathf.Approximately(footer.LastFontSize, adjustedSize))
            {
                footer.LastFontSize = adjustedSize;
                footer.Text.fontSize = adjustedSize;
                changed = true;
            }
            if (!string.Equals(footer.LastText, summary, StringComparison.Ordinal))
            {
                footer.LastText = summary;
                footer.Text.text = summary;
                changed = true;
            }
            if (!footer.Root.activeSelf)
            {
                footer.Root.SetActive(true);
                changed = true;
            }

            Transform tr = footer.Root.transform;
            if (tr.parent != null && tr.GetSiblingIndex() != tr.parent.childCount - 1)
            {
                tr.SetAsLastSibling();
                changed = true;
            }

            // #8 防护：严禁在 Harmony Postfix 内同步调用 ForceMeshUpdate / ForceRebuildLayoutImmediate
            // （防止在 Tooltip 锁定切屏或嵌套布局期间触发重入崩溃/死循环），统一改为安全的帧末延迟标脏
            if (changed)
            {
                if (footer.BoxRect != null && footer.BoxRect.gameObject.activeInHierarchy)
                {
                    LayoutRebuilder.MarkLayoutForRebuild(footer.BoxRect);
                }
                if (footer.LayoutParent != null && footer.LayoutParent.gameObject.activeInHierarchy)
                {
                    LayoutRebuilder.MarkLayoutForRebuild(footer.LayoutParent);
                }
            }
        }
        finally
        {
            _inTooltipFooterRefreshDepth--;
        }
    }

    private float ResolveNativeTooltipFontSize(Component tooltipCtrl)
    {
        if (!tooltipCtrl || !tooltipCtrl.gameObject) return 24f;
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
        if (!root) return 0f;
        var texts = root.GetComponentsInChildren<TMP_Text>(includeInactive: true);
        if (texts == null) return 0f;
        for (int i = 0; i < texts.Length; i++)
        {
            var t = texts[i];
            if (!t || t.fontSize < 10f) continue;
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
        if (tooltipCtrlObj is not Component ctrlComp || !ctrlComp) return;
        int key = ctrlComp.GetInstanceID();
        if (_tooltipFooters.TryGetValue(key, out var entry))
        {
            if (entry == null || !entry.Root)
            {
                _tooltipFooters.Remove(key);
                return;
            }
            if (entry.Root.activeSelf)
            {
                entry.Root.SetActive(false);
                // ResetValues 析构/重置流程中严禁触发布局重建；仅在活跃场景下异步标脏
                if (_inTooltipResetDepth == 0 && entry.LayoutParent != null && entry.LayoutParent.gameObject.activeInHierarchy)
                {
                    LayoutRebuilder.MarkLayoutForRebuild(entry.LayoutParent);
                }
            }
        }
    }

    private void HideAllTooltipFootersSafe()
    {
        if (_tooltipFooters.Count == 0) return;
        _deadTooltipKeysScratch.Clear();
        foreach (var kv in _tooltipFooters)
        {
            var entry = kv.Value;
            if (entry == null || !entry.Root)
            {
                _deadTooltipKeysScratch.Add(kv.Key);
                continue;
            }
            if (entry.Root.activeSelf)
            {
                entry.Root.SetActive(false);
            }
        }
        for (int i = 0; i < _deadTooltipKeysScratch.Count; i++)
        {
            _tooltipFooters.Remove(_deadTooltipKeysScratch[i]);
        }
        _deadTooltipKeysScratch.Clear();
    }

    private TooltipFooterEntry GetOrCreateTooltipFooter(Component tooltipCtrl)
    {
        if (!tooltipCtrl || !tooltipCtrl.gameObject) return null;

        int key = tooltipCtrl.GetInstanceID();
        if (_tooltipFooters.TryGetValue(key, out var existing))
        {
            if (existing?.Root != null && existing.Text != null) return existing;
            _tooltipFooters.Remove(key);
        }

        // 顺手清理已销毁的历史 Tooltip 引用，防止长期游玩字典增长
        if (_tooltipFooters.Count > 12)
        {
            _deadTooltipKeysScratch.Clear();
            foreach (var kv in _tooltipFooters)
            {
                if (kv.Value == null || !kv.Value.Root || !kv.Value.Text)
                {
                    _deadTooltipKeysScratch.Add(kv.Key);
                }
            }
            for (int i = 0; i < _deadTooltipKeysScratch.Count; i++)
            {
                _tooltipFooters.Remove(_deadTooltipKeysScratch[i]);
            }
            _deadTooltipKeysScratch.Clear();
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
            insideLayoutGroup = attachParent != null && attachParent.GetComponent<LayoutGroup>() != null;
        }

        if (!attachParent) return null;

        // 若同父级下已有历史注入节点，优先复用避免同帧 Destroy + 重名重建冲突
        var existingChild = attachParent.Find(TooltipFooterName);
        if (existingChild != null)
        {
            var existingTmp = existingChild.GetComponentInChildren<TextMeshProUGUI>(includeInactive: true);
            if (existingTmp != null && existingChild is RectTransform existingBoxRt)
            {
                var reused = new TooltipFooterEntry
                {
                    Root = existingChild.gameObject,
                    BoxRect = existingBoxRt,
                    Text = existingTmp,
                    LayoutParent = attachParent as RectTransform,
                };
                _tooltipFooters[key] = reused;
                return reused;
            }
            existingChild.gameObject.name = TooltipFooterName + "_Obsolete";
            existingChild.gameObject.SetActive(false);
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
        if (!insideLayoutGroup)
        {
            boxRt.anchorMin = new Vector2(0f, 0f);
            boxRt.anchorMax = new Vector2(1f, 0f);
            boxRt.pivot = new Vector2(0.5f, 1f);
            boxRt.anchoredPosition = new Vector2(0f, -4f);
            boxRt.sizeDelta = new Vector2(0f, 0f);
        }

        var vlg = box.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(10, 10, 6, 6);
        vlg.childAlignment = TextAnchor.UpperLeft;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        if (!insideLayoutGroup)
        {
            // 仅非 LayoutGroup 宿主打底时加 ContentSizeFitter，避免与原版父级 VerticalLayoutGroup 产生驱动冲突
            var csf = box.AddComponent<ContentSizeFitter>();
            csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        }

        var le = box.AddComponent<LayoutElement>();
        le.flexibleWidth = 1f;
        le.flexibleHeight = 0f;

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
            _tickerComp = _tickerGo.AddComponent<AdvisorHudTicker>();
            _tickerComp.Owner = this;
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
        BuildCombatControlPanelHud(_hudCanvas.transform);
        BuildCurvePanelHud(_hudCanvas.transform);
        BuildEncounterPreviewHud(_hudCanvas.transform);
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
            _tickerComp = null;
        }
        if (_uiRootGo != null)
        {
            UnityEngine.Object.Destroy(_uiRootGo);
            _uiRootGo = null;
            _hudCanvas = null;
            _canvasRt = null;
            _hasStashAnchoredPos = false;
            _curveGraphic = null;
            _stashDigestGo = null;
            _stashDigestRt = null;
            _stashDigestBg = null;
            _combatControlGo = null;
            _combatControlRt = null;
            _combatControlBg = null;
            _combatTimerText = null;
            _combatSpeedBtn = null;
            _combatSpeedText = null;
            _combatPauseBtn = null;
            _combatPauseBarsGo = null;
            _combatPauseBarLeft = null;
            _combatPauseBarRight = null;
            _combatResumeGlyphText = null;
            _hasRenderedCombatControlOnce = false;
            _enchantmentDrawerGo = null;
            _enchantmentDrawerTitleText = null;
            _enchantmentDrawerBodyText = null;
            _chipTooltipToggleBtn = null;
            _chipEnchantToggleBtn = null;
            _encounterPreviewGo = null;
            _encounterPreviewRt = null;
            _encounterPreviewTitleText = null;
            _encounterPreviewDescText = null;
            _encounterPreviewRulesText = null;
            _encounterPreviewChoicesHeaderText = null;
            _encounterPreviewScroll = null;
            _encounterPreviewScrollLayout = null;
            _encounterPreviewFooterText = null;
            _lastRenderedEncounterPreviewKey = string.Empty;
        }

        Array.Clear(_monsterBadges, 0, _monsterBadges.Length);
        Array.Clear(_stashDigestCols, 0, _stashDigestCols.Length);
        Array.Clear(_stashDigestRows, 0, _stashDigestRows.Length);
        _ui.Dispose();
    }

    // ── UI ①：野怪三选一战前胜率徽标池 ───────────────────────────────────────

    private void BuildMonsterWinRateBadgePool(Transform parent)
    {
        for (int i = 0; i < MonsterBadgePoolSize; i++)
        {
            // 极简单行微胶囊（默认 ~96×24，面积缩减 >60%；悬停或点击原地展开详版浮泡含任务完成预览与 + 追加采样）
            var box = _ui.CreateBox($"AdvisorMonsterBadge_{i}", parent, NativeUguiFactory.ColPanelBg, rounded: true, raycastTarget: true);
            var rt = (RectTransform)box.transform;
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0f);
            rt.sizeDelta = new Vector2(96f, 24f);

            var border = _ui.AddOutlineOverlay(box.transform, NativeUguiFactory.ColGoldDim);

            var hlg = box.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(8, 8, 3, 3);
            hlg.spacing = 4f;
            hlg.childAlignment = TextAnchor.MiddleCenter;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            var csf = box.AddComponent<ContentSizeFitter>();
            csf.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var headline = _ui.CreateText("Headline", box.transform, "—", 12.5f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.Center, wrap: false);
            headline.raycastTarget = false;
            NativeUguiFactory.SetLayout(headline.gameObject, minW: 54f, minH: 18f);

            // 详版悬停/点击展开浮泡（ignoreLayout = true 避免撑大折叠态微胶囊）
            var popGo = _ui.CreateBox("DetailPopover", box.transform, new Color(0.06f, 0.055f, 0.095f, 0.96f), rounded: true, raycastTarget: true);
            var popLe = popGo.AddComponent<LayoutElement>();
            popLe.ignoreLayout = true;
            var popRt = (RectTransform)popGo.transform;
            popRt.anchorMin = new Vector2(0.5f, 1f);
            popRt.anchorMax = new Vector2(0.5f, 1f);
            popRt.pivot = new Vector2(0.5f, 0f);
            popRt.anchoredPosition = new Vector2(0f, 6f);
            popRt.sizeDelta = new Vector2(246f, 64f);
            _ui.AddOutlineOverlay(popGo.transform, NativeUguiFactory.ColGold);

            var popVlg = popGo.AddComponent<VerticalLayoutGroup>();
            popVlg.padding = new RectOffset(10, 10, 7, 7);
            popVlg.spacing = 5f;
            popVlg.childAlignment = TextAnchor.UpperLeft;
            popVlg.childControlWidth = true;
            popVlg.childControlHeight = true;
            popVlg.childForceExpandWidth = true;
            popVlg.childForceExpandHeight = false;

            var popCsf = popGo.AddComponent<ContentSizeFitter>();
            popCsf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            popCsf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var detailText = _ui.CreateText("Subline", popGo.transform, "", 11.5f, NativeUguiFactory.ColCream, FontStyles.Normal, TextAlignmentOptions.TopLeft, wrap: true);
            detailText.raycastTarget = false;
            NativeUguiFactory.SetLayout(detailText.gameObject, minW: 226f, minH: 18f);

            int slotIdx = i;
            var moreBtn = _ui.CreateButton(
                "BtnMore",
                popGo.transform,
                "+ 追加采样",
                11.5f,
                NativeUguiFactory.ColGoldBtn,
                NativeUguiFactory.ColGoldBtnHover,
                Color.white,
                () => OnMonsterMoreClicked(slotIdx),
                NativeUguiFactory.ColGold,
                FontStyles.Bold,
                TextAlignmentOptions.Center,
                padH: 8,
                padV: 2);
            NativeUguiFactory.SetLayout(moreBtn.Root, minW: 112f, minH: 22f, prefH: 22f);

            popGo.SetActive(false);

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

            var view = new MonsterBadgeView
            {
                Root = box,
                Rect = rt,
                Bg = box.GetComponent<Image>(),
                Border = border,
                HeadlineText = headline,
                SublineText = detailText,
                DetailPopoverGo = popGo,
                DetailPopoverRt = popRt,
                MoreBtn = moreBtn,
            };

            var pillTrigger = box.AddComponent<MonsterBadgePopoverTrigger>();
            pillTrigger.OnHoverChanged = hovered =>
            {
                view.PillHovered = hovered;
                view.SyncPopoverVisibility();
            };
            pillTrigger.OnClicked = () =>
            {
                if (drag.WasRecentlyDragged()) return;
                view.ClickPinned = !view.ClickPinned;
                view.SyncPopoverVisibility();
            };

            var popTrigger = popGo.AddComponent<MonsterBadgePopoverTrigger>();
            popTrigger.OnHoverChanged = hovered =>
            {
                view.PopoverHovered = hovered;
                view.SyncPopoverVisibility();
            };

            box.SetActive(false);
            _monsterBadges[i] = view;
        }
    }

    private void OnMonsterMoreClicked(int slotIdx)
    {
        if (slotIdx < 0 || slotIdx >= _monsterBadges.Length) return;
        var view = _monsterBadges[slotIdx];
        if (view == null || view.BoundFrozen || string.IsNullOrWhiteSpace(view.BoundInstanceId)) return;
        RequestMonsterMoreSamples(view.BoundInstanceId, view.BoundSamples);
    }

    // ── UI ②：左下角 LKI 风格背包精准提醒 & 变值货币追踪胶囊 ─────────────────

    private void BuildStashDigestHud(Transform parent)
    {
        _stashDigestGo = _ui.CreateBox(
            "AdvisorStashDigestHud",
            parent,
            AdvisorHudCore.ColLkiCardBg,
            rounded: true,
            raycastTarget: true);
        _stashDigestBg = _stashDigestGo.GetComponent<Image>();
        _ui.AddOutlineOverlay(_stashDigestGo.transform, AdvisorHudCore.ColLkiCardBorder);

        _stashDigestRt = (RectTransform)_stashDigestGo.transform;
        _stashDigestRt.anchorMin = new Vector2(0.5f, 0.5f);
        _stashDigestRt.anchorMax = new Vector2(0.5f, 0.5f);
        _stashDigestRt.pivot = new Vector2(0f, 0f);
        _stashDigestRt.sizeDelta = new Vector2(210f, 36f);

        var rootHlg = _stashDigestGo.AddComponent<HorizontalLayoutGroup>();
        rootHlg.padding = new RectOffset(13, 14, 9, 9);
        rootHlg.spacing = 16f;
        rootHlg.childAlignment = TextAnchor.UpperLeft;
        rootHlg.childControlWidth = true;
        rootHlg.childControlHeight = true;
        rootHlg.childForceExpandWidth = false;
        rootHlg.childForceExpandHeight = false;

        var csf = _stashDigestGo.AddComponent<ContentSizeFitter>();
        csf.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        // 整张胶囊可直接拖动保存偏移，无需冗余「背包(N) / 拖动」标题占空间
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

        for (int col = 0; col < StashDigestMaxCols; col++)
        {
            var colGo = _ui.CreateVerticalGroup($"StashCol_{col}", _stashDigestGo.transform, spacing: 7f);
            colGo.SetActive(col == 0);
            _stashDigestCols[col] = colGo;

            for (int r = 0; r < StashDigestRowsPerCol; r++)
            {
                int idx = col * StashDigestRowsPerCol + r;
                var rowGo = new GameObject($"StashHintRow_{idx}", typeof(RectTransform));
                rowGo.transform.SetParent(colGo.transform, worldPositionStays: false);
                var rowVlg = rowGo.AddComponent<VerticalLayoutGroup>();
                rowVlg.spacing = 0f;
                rowVlg.childAlignment = TextAnchor.UpperLeft;
                rowVlg.childControlWidth = true;
                rowVlg.childControlHeight = true;
                rowVlg.childForceExpandWidth = true;
                rowVlg.childForceExpandHeight = false;

                // 模式 A：圆点提示行（8px 圆点 + 9px 间距 + 单行文本，对齐 LKI ● 美食家巧克力不上场?）
                var dotRow = _ui.CreateHorizontalRow("DotRow", rowGo.transform, spacing: 9f);
                var dotHlg = dotRow.GetComponent<HorizontalLayoutGroup>();
                dotHlg.childAlignment = TextAnchor.MiddleLeft;
                dotHlg.childForceExpandWidth = false;

                var dotGo = new GameObject("Dot", typeof(RectTransform));
                dotGo.transform.SetParent(dotRow.transform, worldPositionStays: false);
                NativeUguiFactory.SetLayout(dotGo, minW: 8f, prefW: 8f, minH: 8f, prefH: 8f);
                var dotImg = dotGo.AddComponent<Image>();
                dotImg.sprite = _ui.CircleSprite;
                dotImg.color = AdvisorHudCore.ColLkiDotGold;
                dotImg.raycastTarget = false;

                var dotTxt = _ui.CreateText(
                    "DotTxt",
                    dotRow.transform,
                    string.Empty,
                    13.5f,
                    AdvisorHudCore.ColLkiDotGold,
                    FontStyles.Normal,
                    TextAlignmentOptions.MidlineLeft,
                    wrap: false,
                    raycastTarget: false);
                NativeUguiFactory.SetLayout(dotTxt.gameObject, minH: 19f);

                // 模式 B：动态货币/核心进度条行（上行左名右值 + MAX，下行 4px 品级色进度条）
                var barRow = _ui.CreateVerticalGroup("BarRow", rowGo.transform, spacing: 4f);
                NativeUguiFactory.SetLayout(barRow, minW: 176f, prefW: 186f);

                var barHdr = _ui.CreateHorizontalRow("BarHdr", barRow.transform, spacing: 8f);
                var barNameTxt = _ui.CreateText(
                    "BarName",
                    barHdr.transform,
                    string.Empty,
                    13f,
                    AdvisorHudCore.ColLkiBarTitle,
                    FontStyles.Normal,
                    TextAlignmentOptions.MidlineLeft,
                    wrap: false,
                    raycastTarget: false);
                NativeUguiFactory.SetLayout(barNameTxt.gameObject, flexW: 1f, minH: 18f);

                var barValTxt = _ui.CreateText(
                    "BarVal",
                    barHdr.transform,
                    string.Empty,
                    12.5f,
                    AdvisorHudCore.ColLkiTierSilver,
                    FontStyles.Bold,
                    TextAlignmentOptions.MidlineRight,
                    wrap: false,
                    raycastTarget: false);
                NativeUguiFactory.SetLayout(barValTxt.gameObject, minW: 48f, minH: 18f);

                var trackGo = _ui.CreateBox("BarTrack", barRow.transform, AdvisorHudCore.ColLkiBarTrack, rounded: true, raycastTarget: false);
                NativeUguiFactory.SetLayout(trackGo, minH: 4f, prefH: 4f);
                var trackImg = trackGo.GetComponent<Image>();

                var fillGo = _ui.CreateBox("BarFill", trackGo.transform, AdvisorHudCore.ColLkiTierSilver, rounded: true, raycastTarget: false);
                var fillRt = (RectTransform)fillGo.transform;
                fillRt.anchorMin = new Vector2(0f, 0f);
                fillRt.anchorMax = new Vector2(0f, 1f);
                fillRt.offsetMin = Vector2.zero;
                fillRt.offsetMax = Vector2.zero;
                var fillImg = fillGo.GetComponent<Image>();

                dotRow.SetActive(false);
                barRow.SetActive(false);
                rowGo.SetActive(false);

                _stashDigestRows[idx] = new StashDigestRowView
                {
                    Root = rowGo,
                    DotContainer = dotRow,
                    DotImage = dotImg,
                    DotText = dotTxt,
                    BarContainer = barRow,
                    BarNameText = barNameTxt,
                    BarValueText = barValTxt,
                    BarTrackBg = trackImg,
                    BarFillImage = fillImg,
                    BarFillRt = fillRt,
                };
            }
        }

        _stashDigestGo.SetActive(false);
    }

    // ── UI ②.5：右下角常驻战斗计时与倍速/暂停控制栏（对齐 LKI 截图 1/2）──────

    private void BuildCombatControlPanelHud(Transform parent)
    {
        _combatControlGo = _ui.CreateBox(
            "AdvisorCombatControlPanel",
            parent,
            AdvisorHudCore.ColCombatPanelBg,
            rounded: true,
            raycastTarget: true);
        _combatControlBg = _combatControlGo.GetComponent<Image>();
        _ui.AddOutlineOverlay(_combatControlGo.transform, AdvisorHudCore.ColCombatPanelBorder);

        _combatControlRt = (RectTransform)_combatControlGo.transform;
        _combatControlRt.anchorMin = new Vector2(1f, 0f);
        _combatControlRt.anchorMax = new Vector2(1f, 0f);
        _combatControlRt.pivot = new Vector2(1f, 0f);
        _combatControlRt.sizeDelta = new Vector2(114f, 64f);

        var vlg = _combatControlGo.AddComponent<VerticalLayoutGroup>();
        vlg.padding = new RectOffset(6, 6, 4, 4);
        vlg.spacing = 2f;
        vlg.childAlignment = TextAnchor.MiddleCenter;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;

        // 整块面板支持拖拽微调位置（自动持久化，不阻挡下方按钮点击）
        var drag = _combatControlGo.AddComponent<HudFreeDragBehavior>();
        drag.GetCurrentOffset = GetCombatControlPanelOffset;
        drag.OnOffsetChanged = SetCombatControlPanelOffset;

        // 上半区：等宽战斗计时器（如 0:33.80 / 0:00.00），右键非战斗态可一键清零
        var timerRow = new GameObject("TimerArea", typeof(RectTransform));
        timerRow.transform.SetParent(_combatControlGo.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(timerRow, minH: 26f, prefH: 26f);
        var timerImg = timerRow.AddComponent<Image>();
        timerImg.color = new Color(0f, 0f, 0f, 0.001f);
        timerImg.raycastTarget = true;
        var timerRightClick = timerRow.AddComponent<RightClickRelay>();
        timerRightClick.OnRightClick = () =>
        {
            if (!_combatClockRunning) ResetCombatClock();
        };

        _combatTimerText = _ui.CreateText(
            "TimerTxt",
            timerRow.transform,
            "<mspace=0.58em>0:00.00</mspace>",
            18f,
            AdvisorHudCore.ColCombatTimerIdle,
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: false,
            raycastTarget: false);
        var timerTxtRt = _combatTimerText.rectTransform;
        timerTxtRt.anchorMin = Vector2.zero;
        timerTxtRt.anchorMax = Vector2.one;
        timerTxtRt.offsetMin = Vector2.zero;
        timerTxtRt.offsetMax = Vector2.zero;

        // 水平细分割线
        var hDivGo = new GameObject("HDivider", typeof(RectTransform));
        hDivGo.transform.SetParent(_combatControlGo.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(hDivGo, minH: 1f, prefH: 1f);
        var hDivImg = hDivGo.AddComponent<Image>();
        hDivImg.color = AdvisorHudCore.ColCombatPanelDivider;
        hDivImg.raycastTarget = false;

        // 下半区：左侧倍速切换（1×~5×） + 竖分割线 + 右侧暂停/继续（|| / ▶）
        var ctrlRow = _ui.CreateHorizontalRow("ControlRow", _combatControlGo.transform, spacing: 2f);
        var ctrlHlg = ctrlRow.GetComponent<HorizontalLayoutGroup>();
        ctrlHlg.childAlignment = TextAnchor.MiddleCenter;
        ctrlHlg.childForceExpandWidth = false;
        ctrlHlg.childForceExpandHeight = true;
        NativeUguiFactory.SetLayout(ctrlRow, minH: 26f, prefH: 26f);

        // 左按钮：倍速循环（左键步进 1×→2×→3×→4×→5×→1×，右键直接复归 1×）
        var speedGo = _ui.CreateBox("BtnCombatSpeed", ctrlRow.transform, new Color(1f, 1f, 1f, 0.01f), rounded: true, raycastTarget: true);
        NativeUguiFactory.SetLayout(speedGo, flexW: 1f, minH: 24f);
        _combatSpeedBtn = speedGo.AddComponent<Button>();
        _combatSpeedBtn.targetGraphic = speedGo.GetComponent<Image>();
        NativeUguiFactory.ApplyButtonColors(
            _combatSpeedBtn,
            new Color(1f, 1f, 1f, 0.01f),
            new Color(1f, 1f, 1f, 0.12f));
        _combatSpeedBtn.onClick.AddListener(() =>
        {
            if (drag.WasRecentlyDragged()) return;
            OnCombatSpeedCycleClicked();
        });
        var speedRightClick = speedGo.AddComponent<RightClickRelay>();
        speedRightClick.OnRightClick = OnCombatSpeedResetClicked;

        _combatSpeedText = _ui.CreateText(
            "SpeedLabel",
            speedGo.transform,
            "1×",
            13.5f,
            AdvisorHudCore.ColCombatTimerIdle,
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: false,
            raycastTarget: false);
        var speedTxtRt = _combatSpeedText.rectTransform;
        speedTxtRt.anchorMin = Vector2.zero;
        speedTxtRt.anchorMax = Vector2.one;
        speedTxtRt.offsetMin = Vector2.zero;
        speedTxtRt.offsetMax = Vector2.zero;

        // 中央竖分割线
        var vDivGo = new GameObject("VDivider", typeof(RectTransform));
        vDivGo.transform.SetParent(ctrlRow.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(vDivGo, minW: 1f, prefW: 1f, minH: 16f, prefH: 16f);
        var vDivImg = vDivGo.AddComponent<Image>();
        vDivImg.color = AdvisorHudCore.ColCombatPanelDivider;
        vDivImg.raycastTarget = false;

        // 右按钮：战斗暂停/继续（使用几何双竖条绘制 ||，清晰锐利，暂停态切为 ▶ 并亮金色）
        var pauseGo = _ui.CreateBox("BtnCombatPause", ctrlRow.transform, new Color(1f, 1f, 1f, 0.01f), rounded: true, raycastTarget: true);
        NativeUguiFactory.SetLayout(pauseGo, flexW: 1f, minH: 24f);
        _combatPauseBtn = pauseGo.AddComponent<Button>();
        _combatPauseBtn.targetGraphic = pauseGo.GetComponent<Image>();
        NativeUguiFactory.ApplyButtonColors(
            _combatPauseBtn,
            new Color(1f, 1f, 1f, 0.01f),
            new Color(1f, 1f, 1f, 0.12f));
        _combatPauseBtn.onClick.AddListener(() =>
        {
            if (drag.WasRecentlyDragged()) return;
            OnCombatPauseToggleClicked();
        });

        _combatPauseBarsGo = new GameObject("PauseIconBars", typeof(RectTransform));
        _combatPauseBarsGo.transform.SetParent(pauseGo.transform, worldPositionStays: false);
        var barsRt = (RectTransform)_combatPauseBarsGo.transform;
        barsRt.anchorMin = new Vector2(0.5f, 0.5f);
        barsRt.anchorMax = new Vector2(0.5f, 0.5f);
        barsRt.pivot = new Vector2(0.5f, 0.5f);
        barsRt.sizeDelta = new Vector2(10f, 12f);

        var barL = new GameObject("BarL", typeof(RectTransform));
        barL.transform.SetParent(_combatPauseBarsGo.transform, worldPositionStays: false);
        var barLRt = (RectTransform)barL.transform;
        barLRt.anchorMin = new Vector2(0f, 0f);
        barLRt.anchorMax = new Vector2(0f, 1f);
        barLRt.pivot = new Vector2(0f, 0.5f);
        barLRt.anchoredPosition = Vector2.zero;
        barLRt.sizeDelta = new Vector2(3f, 0f);
        _combatPauseBarLeft = barL.AddComponent<Image>();
        _combatPauseBarLeft.color = AdvisorHudCore.ColCombatTimerIdle;
        _combatPauseBarLeft.raycastTarget = false;

        var barR = new GameObject("BarR", typeof(RectTransform));
        barR.transform.SetParent(_combatPauseBarsGo.transform, worldPositionStays: false);
        var barRRt = (RectTransform)barR.transform;
        barRRt.anchorMin = new Vector2(1f, 0f);
        barRRt.anchorMax = new Vector2(1f, 1f);
        barRRt.pivot = new Vector2(1f, 0.5f);
        barRRt.anchoredPosition = Vector2.zero;
        barRRt.sizeDelta = new Vector2(3f, 0f);
        _combatPauseBarRight = barR.AddComponent<Image>();
        _combatPauseBarRight.color = AdvisorHudCore.ColCombatTimerIdle;
        _combatPauseBarRight.raycastTarget = false;

        _combatResumeGlyphText = _ui.CreateText(
            "ResumeGlyph",
            pauseGo.transform,
            "▶",
            12.5f,
            AdvisorHudCore.ColLkiDotGold,
            FontStyles.Bold,
            TextAlignmentOptions.Center,
            wrap: false,
            raycastTarget: false);
        var resRt = _combatResumeGlyphText.rectTransform;
        resRt.anchorMin = Vector2.zero;
        resRt.anchorMax = Vector2.one;
        resRt.offsetMin = new Vector2(1f, 0f);
        resRt.offsetMax = Vector2.zero;
        _combatResumeGlyphText.gameObject.SetActive(false);

        ApplyCombatControlPanelOffset();
        _combatControlGo.SetActive(false);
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

        // 3b. 控制条 3：一键显隐「卡牌提示」与「全附魔一览」（无需打开 F8 面板）
        var ctrlRow3 = _ui.CreateHorizontalRow("CtrlRow3", _curvePanelGo.transform, spacing: 5f);
        _chipTooltipToggleBtn = _ui.CreateButton("ChipTooltipHint", ctrlRow3.transform, "卡牌提示", 11f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
            () =>
            {
                bool next = !IsTooltipTriggerChainFeatureEnabled();
                if (BazaarLauncherPlugin.AdvisorShowTooltipTriggerChain != null)
                {
                    BazaarLauncherPlugin.AdvisorShowTooltipTriggerChain.Value = next;
                    BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
                }
                if (!next)
                {
                    HideAllTooltipFootersSafe();
                }
                RefreshChartControlsAndAxisLabels();
            }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(_chipTooltipToggleBtn.Root, flexW: 1f, minH: 22f);

        _chipEnchantToggleBtn = _ui.CreateButton("ChipEnchantPreview", ctrlRow3.transform, "附魔一览", 11f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
            () =>
            {
                _showEnchantmentDrawer = !_showEnchantmentDrawer;
                ApplyActiveEnchantmentPreviewToUi();
                RefreshChartControlsAndAxisLabels();
            }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(_chipEnchantToggleBtn.Root, flexW: 1f, minH: 22f);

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

        // 9. 悬停/查看物品的全附魔中文一览抽屉（位于军师侧栏内，绝不遮挡原版卡面与词条）
        _enchantmentDrawerGo = _ui.CreateCard(
            "EnchantmentPreviewDrawer",
            _curvePanelGo.transform,
            new Color(0.06f, 0.05f, 0.09f, 0.96f),
            new Color(0.70f, 0.56f, 0.20f, 0.65f),
            padH: 8,
            padV: 6,
            spacing: 3f);
        _enchantmentDrawerTitleText = _ui.CreateText("EnchTitle", _enchantmentDrawerGo.transform, "全附魔一览", 11.5f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.MidlineLeft, wrap: true);
        _enchantmentDrawerBodyText = _ui.CreateText("EnchBody", _enchantmentDrawerGo.transform, string.Empty, 10.6f, NativeUguiFactory.ColCream, FontStyles.Normal, TextAlignmentOptions.TopLeft, wrap: true);
        _enchantmentDrawerGo.SetActive(false);

        _collapsedEarGo.SetActive(false);
        _curvePanelGo.SetActive(false);
        RefreshChartControlsAndAxisLabels();
        Desktop.Handle(8, this);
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
            var c = AdvisorHudCore.ColLkiCardBg;
            c.a = Mathf.Clamp(opacity, 0.45f, 0.96f);
            _stashDigestBg.color = c;
        }
        if (_combatControlBg != null)
        {
            var c = AdvisorHudCore.ColCombatPanelBg;
            c.a = Mathf.Clamp(opacity, 0.45f, 0.96f);
            _combatControlBg.color = c;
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
        for (int i = 0; i < _stashDigestRows.Length; i++)
        {
            var r = _stashDigestRows[i];
            if (r == null) continue;
            if (r.DotText != null) r.DotText.fontSize = Mathf.Round(13.5f * fs);
            if (r.BarNameText != null) r.BarNameText.fontSize = Mathf.Round(13f * fs);
            if (r.BarValueText != null) r.BarValueText.fontSize = Mathf.Round(12.5f * fs);
        }
        if (_combatTimerText != null) _combatTimerText.fontSize = Mathf.Round(18f * fs);
        if (_combatSpeedText != null) _combatSpeedText.fontSize = Mathf.Round(13.5f * fs);
        if (_combatResumeGlyphText != null) _combatResumeGlyphText.fontSize = Mathf.Round(12.5f * fs);
        for (int i = 0; i < _monsterBadges.Length; i++)
        {
            if (_monsterBadges[i]?.HeadlineText != null) _monsterBadges[i].HeadlineText.fontSize = Mathf.Round(12.5f * fs);
            if (_monsterBadges[i]?.SublineText != null) _monsterBadges[i].SublineText.fontSize = Mathf.Round(11.5f * fs);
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
        ApplyCombatControlPanelOffset();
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
            bool stripVis = show && !_curvePanelExpanded && R12.Strip(_activePreview, this) && IsHoverPreviewFeatureEnabled();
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
        if (_combatControlGo != null && _combatControlGo.activeSelf != visible) _combatControlGo.SetActive(visible);
        if (!visible && _encounterPreviewGo != null && _encounterPreviewGo.activeSelf) _encounterPreviewGo.SetActive(false);
        for (int i = 0; i < _monsterBadges.Length; i++)
        {
            if (_monsterBadges[i]?.Root != null && _monsterBadges[i].Root.activeSelf != visible)
            {
                _monsterBadges[i].Root.SetActive(visible);
            }
        }
        if (!visible)
        {
            HideAllTooltipFootersSafe();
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

        // 检测到开启新一局（RunId 切换）时自动清零战斗计时器（对齐 LKI 开局 0:00.00）
        if (!string.IsNullOrEmpty(st.RunId) && !string.Equals(st.RunId, _lastClockRunId, StringComparison.Ordinal))
        {
            bool hadPrevRun = !string.IsNullOrEmpty(_lastClockRunId);
            _lastClockRunId = st.RunId;
            if (hadPrevRun && !_combatClockRunning)
            {
                ResetCombatClock();
            }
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

    private static bool IsNoEffectOrCannotFitPreview(AdvisorPreviewResponseDto prev)
    {
        if (prev == null) return false;
        return string.Equals(prev.ActionKind, "NoCombatEffect", StringComparison.OrdinalIgnoreCase)
            || string.Equals(prev.ActionKind, "CannotFit", StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyActivePreviewToUi()
    {
        var prev = R12.Visible(_activePreview);
        if (prev == null || !prev.Ok || !IsHoverPreviewFeatureEnabled())
        {
            _curveGraphic?.ClearPreview();
            if (_previewBannerGo != null && _previewBannerGo.activeSelf) R12.Hide(_previewBannerGo, false, this);
            if (_collapsedPreviewStripGo != null && _collapsedPreviewStripGo.activeSelf) R12.Hide(_collapsedPreviewStripGo, false, this);
            RefreshChartControlsAndAxisLabels();
            R12.Format(this);
            return;
        }

        bool isStashPreview = string.Equals(prev.CandidateType, "StashItem", StringComparison.OrdinalIgnoreCase);
        bool isNoEffectOrCannotFit = IsNoEffectOrCannotFitPreview(prev);

        if (isNoEffectOrCannotFit
            || ((prev.PreviewTotalDamageCurve == null || prev.PreviewTotalDamageCurve.Length == 0)
                && (prev.PreviewTotalDefenseCurve == null || prev.PreviewTotalDefenseCurve.Length == 0)))
        {
            _curveGraphic?.ClearPreview();
        }
        else
        {
            _curveGraphic?.SetPreviewCurves(prev.PreviewTotalDamageCurve, prev.PreviewTotalDefenseCurve, prev.PreviewKillTimeMs);
        }

        string name = string.IsNullOrWhiteSpace(prev.CandidateName) ? "候选预览" : prev.CandidateName;
        string dDmg = AdvisorHudCore.FormatSignedDelta(prev.DeltaDamage);
        string dDef = AdvisorHudCore.FormatSignedDelta(prev.DeltaDefense);
        string dKill = AdvisorHudCore.FormatSignedKillDelta(prev.DeltaKillTimeMs, prev.BaselineKillTimeMs, prev.PreviewKillTimeMs);
        string actionNote = prev.ActionNote?.Trim() ?? string.Empty;
        string summary = prev.Summary?.Trim() ?? string.Empty;

        if (_previewBannerTitleText != null)
        {
            _previewBannerTitleText.text = isStashPreview
                ? $"紫红预览 · [背包] {name}"
                : $"紫红预览 · {name}";
        }
        if (_previewBannerDetailText != null)
        {
            if (isNoEffectOrCannotFit)
            {
                string noteText = !string.IsNullOrEmpty(actionNote)
                    ? actionNote
                    : (!string.IsNullOrEmpty(summary) ? summary : "无直接战斗数值变化");
                _previewBannerDetailText.text = noteText;
            }
            else
            {
                string line = $"伤害 {dDmg}  ·  防御 {dDef}  ·  {dKill}";
                if (!string.IsNullOrEmpty(actionNote)
                    && (string.IsNullOrEmpty(summary) || summary.IndexOf(actionNote, StringComparison.Ordinal) < 0))
                {
                    line += "\n" + actionNote;
                    if (!string.IsNullOrEmpty(summary))
                    {
                        line += " · " + summary;
                    }
                }
                else if (!string.IsNullOrEmpty(summary))
                {
                    line += "\n" + summary;
                }
                _previewBannerDetailText.text = line;
            }
        }
        if (_previewBannerGo != null && !_previewBannerGo.activeSelf)
        {
            _previewBannerGo.SetActive(true);
        }

        if (_collapsedPreviewStripText != null)
        {
            string collapsedName = isStashPreview ? $"[背包] {name}" : name;
            if (isNoEffectOrCannotFit)
            {
                string shortHint = !string.IsNullOrEmpty(actionNote)
                    ? actionNote
                    : (!string.IsNullOrEmpty(summary) ? summary : "无直接战斗变化");
                _collapsedPreviewStripText.text = $"<color=#EA80FC><b>{collapsedName}</b></color>\n{shortHint}";
            }
            else if (isStashPreview && !string.IsNullOrEmpty(actionNote))
            {
                string compactNote = actionNote.Length > 26 ? actionNote.Substring(0, 25) + "…" : actionNote;
                _collapsedPreviewStripText.text = $"<color=#EA80FC><b>{collapsedName}</b></color>\n伤 {dDmg} · 防 {dDef} · {dKill}\n<color=#D6C3E8>{compactNote}</color>";
            }
            else
            {
                _collapsedPreviewStripText.text = $"<color=#EA80FC><b>{collapsedName}</b></color>\n伤 {dDmg} · 防 {dDef} · {dKill}";
            }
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
        StyleChip(_chipTooltipToggleBtn, IsTooltipTriggerChainFeatureEnabled());
        StyleChip(_chipEnchantToggleBtn, _showEnchantmentDrawer);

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

            if (_activePreview != null && _activePreview.Ok && !IsNoEffectOrCannotFitPreview(_activePreview))
            {
                bool isStashPrev = string.Equals(_activePreview.CandidateType, "StashItem", StringComparison.OrdinalIgnoreCase);
                legend += isStashPrev ? " <color=#E040FB>[背包预览]</color>" : " <color=#E040FB>[悬停预览]</color>";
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
        AdvisorHudCore.ResolveEffectiveStashHints(digest, _effectiveStashHints);
        _renderedStashHintCount = Math.Min(StashDigestMaxRows, _effectiveStashHints.Count);

        if (_stashDigestGo == null) return;

        bool needSecondCol = _renderedStashHintCount > StashDigestRowsPerCol;
        if (_stashDigestCols[0] != null)
        {
            bool col0Vis = _renderedStashHintCount > 0;
            if (_stashDigestCols[0].activeSelf != col0Vis) _stashDigestCols[0].SetActive(col0Vis);
        }
        if (_stashDigestCols[1] != null && _stashDigestCols[1].activeSelf != needSecondCol)
        {
            _stashDigestCols[1].SetActive(needSecondCol);
        }

        for (int i = 0; i < StashDigestMaxRows; i++)
        {
            var row = _stashDigestRows[i];
            if (row?.Root == null) continue;
            if (i >= _renderedStashHintCount)
            {
                if (row.Root.activeSelf) row.Root.SetActive(false);
                continue;
            }

            var hint = _effectiveStashHints[i];
            if (hint.IsValueBar)
            {
                if (row.DotContainer != null && row.DotContainer.activeSelf) row.DotContainer.SetActive(false);
                if (row.BarContainer != null && !row.BarContainer.activeSelf) row.BarContainer.SetActive(true);

                string label = !string.IsNullOrWhiteSpace(hint.Name) ? hint.Name.Trim() : hint.Text.Trim();
                string valStr = !string.IsNullOrWhiteSpace(hint.ValueText)
                    ? hint.ValueText.Trim()
                    : (hint.MaxValue > 0
                        ? $"{hint.CurrentValue} / {hint.MaxValue}"
                        : hint.CurrentValue.ToString(CultureInfo.InvariantCulture));
                if (hint.IsMax && valStr.IndexOf("MAX", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    valStr += "  <color=#FFC751><b>MAX</b></color>";
                }

                Color fillCol = AdvisorHudCore.GetStashTierColor(hint.Tier, hint.IsMax);
                if (row.BarNameText != null) row.BarNameText.text = label;
                if (row.BarValueText != null)
                {
                    row.BarValueText.text = valStr;
                    row.BarValueText.color = hint.IsMax ? AdvisorHudCore.ColLkiDotGold : AdvisorHudCore.ColLkiBarTitle;
                }
                if (row.BarFillImage != null) row.BarFillImage.color = fillCol;
                if (row.BarFillRt != null)
                {
                    float ratio = hint.MaxValue > 0
                        ? Mathf.Clamp01((float)hint.CurrentValue / hint.MaxValue)
                        : (hint.IsMax ? 1f : Mathf.Clamp01(hint.CurrentValue > 0 ? 0.5f : 0f));
                    row.BarFillRt.anchorMax = new Vector2(ratio, 1f);
                }
            }
            else
            {
                if (row.BarContainer != null && row.BarContainer.activeSelf) row.BarContainer.SetActive(false);
                if (row.DotContainer != null && !row.DotContainer.activeSelf) row.DotContainer.SetActive(true);

                Color dotCol = AdvisorHudCore.GetStashDotColor(hint.Tone, hint.Kind);
                string text = !string.IsNullOrWhiteSpace(hint.Text) ? hint.Text.Trim() : hint.Name.Trim();
                if (row.DotImage != null) row.DotImage.color = dotCol;
                if (row.DotText != null)
                {
                    row.DotText.text = text;
                    row.DotText.color = dotCol;
                }
            }

            if (!row.Root.activeSelf) row.Root.SetActive(true);
        }

        if (_stashDigestRt != null && _stashDigestGo.activeInHierarchy)
        {
            LayoutRebuilder.MarkLayoutForRebuild(_stashDigestRt);
        }
    }

    private void TrackEnchantmentPreviewForCard(object cardObj)
    {
        if (Desktop.IsActive) return;
        if (cardObj == null || !_wasInRun || !_moduleActive) return;
        try
        {
            object typeVal = GameInspector.GetMember(cardObj, "Type");
            if (typeVal is ECardType ct && ct != ECardType.Item)
                return;
            if (typeVal is not ECardType && !string.Equals(typeVal?.ToString(), "Item", StringComparison.OrdinalIgnoreCase))
                return;

            string templateId = GameInspector.GetMember(cardObj, "TemplateId")?.ToString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(templateId)) return;

            string tier = GameInspector.GetMember(cardObj, "Tier")?.ToString()?.Trim() ?? "Bronze";
            string cacheKey = templateId + "|" + tier;
            if (string.Equals(_lastEnchantmentQueryKey, cacheKey, StringComparison.OrdinalIgnoreCase))
                return;
            _lastEnchantmentQueryKey = cacheKey;

            AdvisorCardEnchantmentsDto cached = null;
            lock (_asyncLock)
            {
                _enchantmentCache.TryGetValue(cacheKey, out cached);
            }
            if (cached != null)
            {
                _activeEnchantmentPreview = cached;
                _enchantmentDirty = true;
                return;
            }

            CancellationToken token;
            lock (_asyncLock)
            {
                if (_moduleCts == null || _moduleCts.IsCancellationRequested) return;
                if (!_enchantmentInFlight.Add(cacheKey)) return;
                token = _moduleCts.Token;
            }

            string queryPath = $"/api/advisor/card-enchantments?templateId={Uri.EscapeDataString(templateId)}&tier={Uri.EscapeDataString(tier)}";
            _ = Task.Run(async () =>
            {
                try
                {
                    var resp = await NameAuth.GetJsonAsync(queryPath, token).ConfigureAwait(false);
                    if (!token.IsCancellationRequested && resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
                    {
                        var parsed = AdvisorHudCore.ParseCardEnchantmentsJson(resp.Body);
                        if (parsed != null && parsed.Ok)
                        {
                            lock (_asyncLock)
                            {
                                if (_enchantmentCache.Count >= 128)
                                    _enchantmentCache.Clear();
                                _enchantmentCache[cacheKey] = parsed;
                            }
                            if (string.Equals(_lastEnchantmentQueryKey, cacheKey, StringComparison.OrdinalIgnoreCase))
                            {
                                _activeEnchantmentPreview = parsed;
                                _enchantmentDirty = true;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    DiagLog.SwallowOnce("CombatAdvisorHud.CardEnchantments", ex);
                }
                finally
                {
                    lock (_asyncLock)
                    {
                        _enchantmentInFlight.Remove(cacheKey);
                    }
                }
            }, token);
        }
        catch { }
    }

    private void ApplyActiveEnchantmentPreviewToUi()
    {
        if (Desktop.IsActive) return;
        if (_enchantmentDrawerGo == null) return;
        var dto = _activeEnchantmentPreview;
        bool shouldShow = _showEnchantmentDrawer && dto != null && dto.Ok && dto.Enchantments != null && dto.Enchantments.Count > 0;
        if (!shouldShow)
        {
            if (_enchantmentDrawerGo.activeSelf) _enchantmentDrawerGo.SetActive(false);
            return;
        }

        string title = string.IsNullOrWhiteSpace(dto.CardName)
            ? $"全附魔一览（{dto.Enchantments.Count}）"
            : $"{dto.CardName} · 全附魔一览（{dto.Enchantments.Count}）";
        if (_enchantmentDrawerTitleText != null) _enchantmentDrawerTitleText.text = title;
        if (_enchantmentDrawerBodyText != null) _enchantmentDrawerBodyText.text = AdvisorHudCore.FormatEnchantmentPreviewRichText(dto);
        if (!_enchantmentDrawerGo.activeSelf) _enchantmentDrawerGo.SetActive(true);
        if (_curvePanelRt != null && _curvePanelGo != null && _curvePanelGo.activeInHierarchy)
        {
            LayoutRebuilder.MarkLayoutForRebuild(_curvePanelRt);
        }
    }

    // ── UI ④.5：右侧非战斗事件预览面板（大盗扎暖棕描金风格 + 内存缓存零延迟切换）──

    private void BuildEncounterPreviewHud(Transform parent)
    {
        _encounterPreviewGo = _ui.CreateCard(
            "AdvisorEncounterPreviewPanel",
            parent,
            NativeUguiFactory.ColPanelBg,
            NativeUguiFactory.ColGold,
            padH: 10,
            padV: 8,
            spacing: 6f);
        _encounterPreviewRt = (RectTransform)_encounterPreviewGo.transform;
        _encounterPreviewRt.anchorMin = new Vector2(1f, 0.5f);
        _encounterPreviewRt.anchorMax = new Vector2(1f, 0.5f);
        _encounterPreviewRt.pivot = new Vector2(1f, 0.5f);
        _encounterPreviewRt.sizeDelta = new Vector2(316f, 360f);

        var rootVlg = _encounterPreviewGo.GetComponent<VerticalLayoutGroup>();
        if (rootVlg != null)
        {
            rootVlg.childControlWidth = true;
            rootVlg.childControlHeight = true;
            rootVlg.childForceExpandWidth = true;
            rootVlg.childForceExpandHeight = false;
        }

        var panelHover = _encounterPreviewGo.AddComponent<MonsterBadgePopoverTrigger>();
        panelHover.OnHoverChanged = hovered =>
        {
            _encounterPreviewPanelHovered = hovered;
            if (!hovered && !_encounterCardHovered && !IsTrackedEncounterTooltipLocked())
            {
                _encounterExitHideDeadline = Time.unscaledTime + 0.12f;
            }
        };

        // 1. 顶栏：事件标题 + × 关闭按钮
        var hdrBox = _ui.CreateBox("HeaderBar", _encounterPreviewGo.transform, NativeUguiFactory.ColHeaderBg, rounded: true, raycastTarget: true);
        var hdrHlg = hdrBox.AddComponent<HorizontalLayoutGroup>();
        hdrHlg.padding = new RectOffset(8, 6, 5, 5);
        hdrHlg.spacing = 6f;
        hdrHlg.childAlignment = TextAnchor.MiddleLeft;
        hdrHlg.childControlWidth = true;
        hdrHlg.childControlHeight = true;
        hdrHlg.childForceExpandWidth = false;
        hdrHlg.childForceExpandHeight = false;
        NativeUguiFactory.SetLayout(hdrBox, minH: 30f);

        _encounterPreviewTitleText = _ui.CreateText(
            "Title",
            hdrBox.transform,
            "事件预览",
            14f,
            NativeUguiFactory.ColGold,
            FontStyles.Bold,
            TextAlignmentOptions.MidlineLeft,
            wrap: true);
        NativeUguiFactory.SetLayout(_encounterPreviewTitleText.gameObject, flexW: 1f, minH: 22f);

        var closeBtn = _ui.CreateButton(
            "BtnCloseEncounterPreview",
            hdrBox.transform,
            "×",
            14f,
            NativeUguiFactory.ColBtnNormal,
            NativeUguiFactory.ColDangerBg,
            NativeUguiFactory.ColCream,
            DismissCurrentEncounterPreview,
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Bold,
            padH: 4,
            padV: 0);
        NativeUguiFactory.SetLayout(closeBtn.Root, minW: 24f, prefW: 24f, minH: 24f, prefH: 24f);

        // 2. 事件简介
        _encounterPreviewDescText = _ui.CreateText(
            "Description",
            _encounterPreviewGo.transform,
            "",
            12f,
            NativeUguiFactory.ColCream,
            FontStyles.Normal,
            TextAlignmentOptions.TopLeft,
            wrap: true);
        _encounterPreviewDescText.gameObject.SetActive(false);

        // 3. 浅绿规则行
        _encounterPreviewRulesText = _ui.CreateText(
            "Rules",
            _encounterPreviewGo.transform,
            "",
            11.5f,
            new Color(0.525f, 0.937f, 0.675f, 1f),
            FontStyles.Normal,
            TextAlignmentOptions.TopLeft,
            wrap: true);
        _encounterPreviewRulesText.gameObject.SetActive(false);

        // 4. 可能选项分组头 + 可滚动列表
        _encounterPreviewChoicesHeaderText = _ui.CreateText(
            "ChoicesHeader",
            _encounterPreviewGo.transform,
            "可能选项",
            11.5f,
            NativeUguiFactory.ColGold,
            FontStyles.Bold,
            TextAlignmentOptions.MidlineLeft,
            wrap: true);

        _encounterPreviewScroll = _ui.CreateScrollView("EncounterChoicesScroll", _encounterPreviewGo.transform);
        if (_encounterPreviewScroll.ScrollRect != null)
        {
            _encounterPreviewScroll.ScrollRect.scrollSensitivity = 28f;
        }
        if (_encounterPreviewScroll.Content != null)
        {
            var contentVlg = _encounterPreviewScroll.Content.GetComponent<VerticalLayoutGroup>();
            if (contentVlg != null)
            {
                contentVlg.spacing = 5f;
                contentVlg.padding = new RectOffset(2, 4, 2, 6);
            }
        }
        _encounterPreviewScrollLayout = _encounterPreviewScroll.Root.GetComponent<LayoutElement>()
            ?? _encounterPreviewScroll.Root.AddComponent<LayoutElement>();
        _encounterPreviewScrollLayout.minHeight = 56f;
        _encounterPreviewScrollLayout.preferredHeight = 200f;
        _encounterPreviewScrollLayout.flexibleHeight = 1f;

        // 5. 底部提示
        _encounterPreviewFooterText = _ui.CreateText(
            "Footer",
            _encounterPreviewGo.transform,
            "事件预览 · 以本局为准",
            10.8f,
            NativeUguiFactory.ColMuted,
            FontStyles.Normal,
            TextAlignmentOptions.MidlineRight,
            wrap: false);
        NativeUguiFactory.SetLayout(_encounterPreviewFooterText.gameObject, minH: 16f, prefH: 16f);

        _encounterPreviewGo.SetActive(false);
    }

    private void HandleEncounterHoverEnter(Component ctrlComp)
    {
        if (ctrlComp == null)
        {
            ClearEncounterPreviewState();
            return;
        }
        try
        {
            if (_encounterIsHeroPortraitProp?.GetValue(ctrlComp) is bool isHero && isHero)
            {
                ClearEncounterPreviewState();
                return;
            }

            object cardObj = ReadCardControllerCardData(ctrlComp);
            if (cardObj == null)
            {
                ClearEncounterPreviewState();
                return;
            }

            object typeVal = GameInspector.GetMember(cardObj, "Type");
            bool isSupportedType = typeVal is ECardType ct
                ? (ct == ECardType.EventEncounter || ct == ECardType.PedestalEncounter)
                : (string.Equals(typeVal?.ToString(), "EventEncounter", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(typeVal?.ToString(), "PedestalEncounter", StringComparison.OrdinalIgnoreCase));
            if (!isSupportedType)
            {
                ClearEncounterPreviewState();
                return;
            }

            string rawTpl = GameInspector.GetMember(cardObj, "TemplateId")?.ToString()?.Trim();
            if (!Guid.TryParse(rawTpl, out Guid tplGuid) || tplGuid == Guid.Empty)
            {
                ClearEncounterPreviewState();
                return;
            }
            string templateId = tplGuid.ToString("D").ToLowerInvariant();

            _selectedEncounterRef = new WeakReference<Component>(ctrlComp);
            _encounterCardHovered = true;
            _encounterExitHideDeadline = 0f;
            _encounterDismissedTemplateId = string.Empty;

            if (!string.Equals(_selectedEncounterTemplateId, templateId, StringComparison.OrdinalIgnoreCase))
            {
                _selectedEncounterTemplateId = templateId;
                _activeEncounterPreview = null;
                _encounterPreviewDirty = true;
            }

            AdvisorEncounterPreviewDto cached = null;
            lock (_asyncLock)
            {
                _encounterPreviewCache.TryGetValue(templateId, out cached);
            }
            if (cached != null)
            {
                _activeEncounterPreview = cached;
                _encounterPreviewDirty = true;
                return;
            }

            FetchEncounterPreviewAsync(templateId);
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CombatAdvisorHud.HandleEncounterHoverEnter", ex);
        }
    }

    private void HandleEncounterHoverExit(Component ctrlComp)
    {
        if (ctrlComp == null || string.IsNullOrEmpty(_selectedEncounterTemplateId)) return;
        if (_selectedEncounterRef != null && _selectedEncounterRef.TryGetTarget(out Component tracked) && tracked != null && !ReferenceEquals(tracked, ctrlComp))
        {
            return;
        }
        _encounterCardHovered = false;
        _encounterExitHideDeadline = Time.unscaledTime + 0.22f;
    }

    internal void DismissCurrentEncounterPreview()
    {
        _encounterDismissedTemplateId = _selectedEncounterTemplateId ?? string.Empty;
        _encounterPreviewPanelHovered = false;
        _encounterCardHovered = false;
        if (_encounterPreviewGo != null && _encounterPreviewGo.activeSelf)
        {
            _encounterPreviewGo.SetActive(false);
        }
        Desktop.OnHostDismissEncounterPreview();
    }

    private void ClearEncounterPreviewState()
    {
        _selectedEncounterRef = null;
        _selectedEncounterTemplateId = string.Empty;
        _encounterCardHovered = false;
        _encounterPreviewPanelHovered = false;
        _encounterExitHideDeadline = 0f;
        _activeEncounterPreview = null;
        _encounterPreviewDirty = false;
        if (_encounterPreviewGo != null && _encounterPreviewGo.activeSelf)
        {
            _encounterPreviewGo.SetActive(false);
        }
    }

    private void FetchEncounterPreviewAsync(string templateId)
    {
        if (!_moduleActive || string.IsNullOrWhiteSpace(templateId)) return;

        CancellationToken token;
        lock (_asyncLock)
        {
            if (_moduleCts == null || _moduleCts.IsCancellationRequested) return;
            if (!_encounterPreviewInFlight.Add(templateId)) return;
            token = _moduleCts.Token;
        }

        string queryPath = $"/api/advisor/encounter-preview?templateId={Uri.EscapeDataString(templateId)}";
        _ = Task.Run(async () =>
        {
            try
            {
                var resp = await NameAuth.GetJsonAsync(queryPath, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
                {
                    var parsed = AdvisorHudCore.ParseEncounterPreviewJson(resp.Body);
                    if (parsed != null && parsed.Ok)
                    {
                        if (string.IsNullOrWhiteSpace(parsed.TemplateId))
                        {
                            parsed.TemplateId = templateId;
                        }
                        lock (_asyncLock)
                        {
                            if (_encounterPreviewCache.Count >= 128)
                            {
                                _encounterPreviewCache.Clear();
                            }
                            _encounterPreviewCache[templateId] = parsed;
                        }
                        if (string.Equals(_selectedEncounterTemplateId, templateId, StringComparison.OrdinalIgnoreCase))
                        {
                            _activeEncounterPreview = parsed;
                            _encounterPreviewDirty = true;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                DiagLog.SwallowOnce("CombatAdvisorHud.EncounterPreview", ex);
            }
            finally
            {
                lock (_asyncLock)
                {
                    _encounterPreviewInFlight.Remove(templateId);
                }
            }
        }, token);
    }

    private void ApplyEncounterPreviewToUi()
    {
        Desktop.Handle(3, this);
        if (_encounterPreviewGo == null || _encounterPreviewScroll?.Content == null) return;

        var dto = _activeEncounterPreview;
        if (dto == null || !dto.Ok || !dto.Supported)
        {
            if (_encounterPreviewGo.activeSelf) R14.Visible(_encounterPreviewGo, false);
            return;
        }

        string renderKey = $"{dto.TemplateId}|{dto.Title}|{dto.Choices.Count}|{dto.TotalChoices}|{dto.HasDynamicPool}";
        if (!string.Equals(_lastRenderedEncounterPreviewKey, renderKey, StringComparison.Ordinal))
        {
            _lastRenderedEncounterPreviewKey = renderKey;

            if (_encounterPreviewTitleText != null)
            {
                _encounterPreviewTitleText.text = string.IsNullOrWhiteSpace(dto.Title) ? "事件预览" : dto.Title.Trim();
            }

            if (_encounterPreviewDescText != null)
            {
                bool hasDesc = !string.IsNullOrWhiteSpace(dto.Description);
                _encounterPreviewDescText.gameObject.SetActive(hasDesc);
                if (hasDesc) _encounterPreviewDescText.text = dto.Description.Trim();
            }

            if (_encounterPreviewRulesText != null)
            {
                bool hasRules = dto.Rules != null && dto.Rules.Count > 0;
                _encounterPreviewRulesText.gameObject.SetActive(hasRules);
                if (hasRules) _encounterPreviewRulesText.text = string.Join("  ·  ", dto.Rules);
            }

            if (_encounterPreviewChoicesHeaderText != null)
            {
                int shown = dto.Choices?.Count ?? 0;
                int total = Math.Max(shown, dto.TotalChoices);
                string hdr = total > shown
                    ? $"可能选项（显示前 {shown} / 共 {total} 项）"
                    : (shown > 0 ? $"可能选项（{shown}）" : "可能选项");
                if (dto.HasDynamicPool) hdr += " · 含随机池";
                _encounterPreviewChoicesHeaderText.text = hdr;
            }

            Transform content = _encounterPreviewScroll.Content;
            for (int i = content.childCount - 1; i >= 0; i--)
            {
                UnityEngine.Object.Destroy(content.GetChild(i).gameObject);
            }

            if (dto.Choices != null && dto.Choices.Count > 0)
            {
                Color itemBorder = new Color(NativeUguiFactory.ColGoldDim.r, NativeUguiFactory.ColGoldDim.g, NativeUguiFactory.ColGoldDim.b, 0.55f);
                for (int i = 0; i < dto.Choices.Count; i++)
                {
                    var ch = dto.Choices[i];
                    if (ch == null) continue;
                    var itemCard = _ui.CreateCard(
                        "Choice_" + i,
                        content,
                        NativeUguiFactory.ColSubCardBg,
                        itemBorder,
                        padH: 8,
                        padV: 5,
                        spacing: 2f);
                    if (!string.IsNullOrWhiteSpace(ch.Title))
                    {
                        _ui.CreateText(
                            "Title",
                            itemCard.transform,
                            ch.Title,
                            12f,
                            NativeUguiFactory.ColGold,
                            FontStyles.Bold,
                            TextAlignmentOptions.TopLeft,
                            wrap: true);
                    }
                    if (!string.IsNullOrWhiteSpace(ch.Description))
                    {
                        _ui.CreateText(
                            "Desc",
                            itemCard.transform,
                            ch.Description,
                            11.2f,
                            NativeUguiFactory.ColCream,
                            FontStyles.Normal,
                            TextAlignmentOptions.TopLeft,
                            wrap: true);
                    }
                }
            }
            else
            {
                string emptyHint = dto.HasDynamicPool
                    ? "该事件选项会按本局进度动态生成。"
                    : "暂无可提前展示的固定选项。";
                _ui.CreateText("EmptyHint", content, emptyHint, 11.5f, NativeUguiFactory.ColMuted, FontStyles.Normal, TextAlignmentOptions.TopLeft, wrap: true);
            }

            if (_encounterPreviewScroll.ScrollRect != null)
            {
                _encounterPreviewScroll.ScrollRect.verticalNormalizedPosition = 1f;
            }
            LayoutRebuilder.ForceRebuildLayoutImmediate(_encounterPreviewScroll.Content);
        }

        ApplyEncounterPreviewLayout(dto);
        Desktop.Handle(4, this);
    }

    private void ApplyEncounterPreviewLayout(AdvisorEncounterPreviewDto dto)
    {
        if (!Desktop.OnHostApplyEncounterPreviewLayout(this)) return;
        if (_encounterPreviewRt == null) return;

        float canvasW = _canvasRt != null && _canvasRt.rect.width > 200f ? _canvasRt.rect.width : 1920f;
        float canvasH = _canvasRt != null && _canvasRt.rect.height > 200f ? _canvasRt.rect.height : 1080f;

        bool f8DockedRight = !string.Equals(BazaarLauncherPlugin.HudDockSide?.Value, "Left", StringComparison.OrdinalIgnoreCase);
        float rightMargin = f8DockedRight ? (HudEdgeDockMath.TuckedWidth + 14f) : 16f;
        const float topReserve = 84f;
        const float bottomReserve = 108f; // 完整避让右下角战斗计时/倍速控制栏

        float panelW = Mathf.Clamp(canvasW * 0.21f, 276f, 336f);
        float maxPanelH = Mathf.Clamp(canvasH - topReserve - bottomReserve, 240f, 540f);

        int choiceCount = dto?.Choices?.Count ?? 0;
        float estChoicesH = choiceCount > 0 ? Mathf.Clamp(choiceCount * 58f + 12f, 68f, maxPanelH - 140f) : 44f;
        if (_encounterPreviewScrollLayout != null)
        {
            _encounterPreviewScrollLayout.preferredHeight = estChoicesH;
        }

        float estHeaderAndMetaH = 92f
            + (dto != null && !string.IsNullOrWhiteSpace(dto.Description) ? 40f : 0f)
            + (dto != null && dto.Rules != null && dto.Rules.Count > 0 ? 26f : 0f);
        float panelH = Mathf.Clamp(estHeaderAndMetaH + estChoicesH, 176f, maxPanelH);
        float centerY = (bottomReserve - topReserve) * 0.5f;

        Vector2 wantSize = new Vector2(panelW, panelH);
        Vector2 wantPos = new Vector2(-rightMargin, centerY);
        if ((_encounterPreviewRt.sizeDelta - wantSize).sqrMagnitude > 0.5f)
        {
            _encounterPreviewRt.sizeDelta = wantSize;
        }
        if ((_encounterPreviewRt.anchoredPosition - wantPos).sqrMagnitude > 0.5f)
        {
            _encounterPreviewRt.anchoredPosition = wantPos;
        }
    }

    private void TickEncounterPreviewPanel(
        float nowUnscaled,
        bool storageOpen,
        bool inCombat,
        bool inPostCombat,
        bool tooltipLocked)
    {
        if (!Desktop.OnHostTickEncounterPreview(this, storageOpen, inCombat, inPostCombat)) return;
        if (_encounterPreviewGo == null) return;
        if (string.IsNullOrEmpty(_selectedEncounterTemplateId))
        {
            if (_encounterPreviewGo.activeSelf) R14.Visible(_encounterPreviewGo, false);
            return;
        }

        bool modalOpen = ReadIsModalOverlayBlockingWorldOverlays()
            || (CustomGameplayUI.Instance != null
                && (CustomGameplayUI.Instance.IsModalPanelOpen || CustomGameplayUI.Instance.IsSkillOverviewOpen));
        bool stateBlocked = IsRunStateBlockingEncounterPreview(_lastObservedStateObj ?? ReadDataCurrentStateObj());
        bool lockedOtherTooltip = tooltipLocked && !IsTrackedEncounterTooltipLocked();

        if (!_wasInRun
            || !IsHudMasterEnabled()
            || storageOpen
            || inCombat
            || inPostCombat
            || ReadIsStorageMoving()
            || modalOpen
            || stateBlocked
            || lockedOtherTooltip
            || IsAnyCardDragging())
        {
            ClearEncounterPreviewState();
            return;
        }

        // 校验被追踪的 EncounterController 仍存活、可见且未换绑
        Component trackedComp = null;
        if (_selectedEncounterRef == null || !_selectedEncounterRef.TryGetTarget(out trackedComp) || !trackedComp || !trackedComp.gameObject || !trackedComp.gameObject.activeInHierarchy)
        {
            ClearEncounterPreviewState();
            return;
        }
        try
        {
            if (_cardCtrlIsVisibleProp != null && _cardCtrlIsVisibleProp.GetValue(trackedComp) is bool vis && !vis)
            {
                ClearEncounterPreviewState();
                return;
            }
            object curCard = ReadCardControllerCardData(trackedComp);
            string curTplRaw = curCard != null ? GameInspector.GetMember(curCard, "TemplateId")?.ToString()?.Trim() : null;
            if (!Guid.TryParse(curTplRaw, out Guid curGuid)
                || !string.Equals(curGuid.ToString("D"), _selectedEncounterTemplateId, StringComparison.OrdinalIgnoreCase))
            {
                ClearEncounterPreviewState();
                return;
            }
        }
        catch
        {
            ClearEncounterPreviewState();
            return;
        }

        if (string.Equals(_selectedEncounterTemplateId, _encounterDismissedTemplateId, StringComparison.OrdinalIgnoreCase))
        {
            if (_encounterPreviewGo.activeSelf) R14.Visible(_encounterPreviewGo, false);
            return;
        }

        if (!_encounterCardHovered && !_encounterPreviewPanelHovered && !IsTrackedEncounterTooltipLocked())
        {
            if (nowUnscaled >= _encounterExitHideDeadline)
            {
                ClearEncounterPreviewState();
                return;
            }
        }

        var dto = _activeEncounterPreview;
        bool canShow = dto != null
            && dto.Ok
            && dto.Supported
            && (string.IsNullOrWhiteSpace(dto.TemplateId)
                || string.Equals(dto.TemplateId.Trim(), _selectedEncounterTemplateId, StringComparison.OrdinalIgnoreCase));

        if (_encounterPreviewGo.activeSelf != canShow)
        {
            R14.Visible(_encounterPreviewGo, canShow);
        }
        if (canShow)
        {
            ApplyEncounterPreviewLayout(dto);
        }
    }

    internal bool IsTrackedEncounterTooltipLocked()
    {
        if (string.IsNullOrEmpty(_selectedEncounterTemplateId)) return false;
        try
        {
            object parent = _getDataTooltipParent != null
                ? _getDataTooltipParent()
                : _dataTooltipParentProp?.GetValue(null);
            if (parent == null || (parent is UnityEngine.Object puo && !puo)) return false;
            object primaryCtrl = _tooltipParentCardCtrlField?.GetValue(parent);
            if (primaryCtrl is not Component ctrlComp || !ctrlComp || !IsTooltipControllerLocked(ctrlComp))
            {
                return false;
            }
            object cardObj = ReadTooltipCurrentCard(ctrlComp);
            if (cardObj == null) return false;
            string tplRaw = GameInspector.GetMember(cardObj, "TemplateId")?.ToString()?.Trim();
            return Guid.TryParse(tplRaw, out Guid g)
                && string.Equals(g.ToString("D"), _selectedEncounterTemplateId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRunStateBlockingEncounterPreview(object curState)
    {
        if (curState == null) return true;
        string name = curState.GetType().Name;
        return name.IndexOf("Combat", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Replay", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("EndOfRun", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Victory", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Defeat", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Recap", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    // ── 世界坐标投影更新（野怪徽标 & LKI 背包提醒胶囊）────────────────────────

    private void UpdateWorldAnchoredOverlays(bool storageOpen, bool inCombat, bool inPostCombat, bool tooltipLocked, bool anyTooltipOpen)
    {
        Camera cam = GetMainCameraSafe();
        bool storageMoving = ReadIsStorageMoving();
        bool modalBlocked = ReadIsModalOverlayBlockingWorldOverlays();

        // 1. 左下角 LKI 背包精准提醒（空提示、开背包、进战斗、全屏锁卡或任意模态弹窗/Recap/新一天过场时彻底隐藏）
        bool showStash = IsStashDigestFeatureEnabled()
            && !storageOpen
            && !storageMoving
            && !inCombat
            && !tooltipLocked
            && !modalBlocked
            && _renderedStashHintCount > 0;

        if (_stashDigestGo != null)
        {
            if (_stashDigestGo.activeSelf != showStash) _stashDigestGo.SetActive(showStash);
            if (showStash && _stashDigestRt != null)
            {
                Rect canvasRect = _canvasRt != null ? _canvasRt.rect : new Rect(-960f, -540f, 1920f, 1080f);
                Vector2 baseAnchor = new Vector2(canvasRect.xMin + 24f, canvasRect.yMin + 150f);
                Transform stashTr = ReadPlayerStashAnchor();
                if (stashTr != null && cam != null && TryProjectWorldToCanvas(cam, stashTr.position, out Vector2 projected))
                {
                    // 贴合左下角背包图标上方偏左（对齐 LKI 截图 1 位置）
                    float bx = Mathf.Clamp(projected.x - 110f, canvasRect.xMin + 16f, canvasRect.xMin + 280f);
                    float by = Mathf.Clamp(projected.y + 68f, canvasRect.yMin + 96f, canvasRect.yMin + 260f);
                    baseAnchor = new Vector2(bx, by);
                }

                float ox = BazaarLauncherPlugin.AdvisorStashDigestOffsetX?.Value ?? 0f;
                float oy = BazaarLauncherPlugin.AdvisorStashDigestOffsetY?.Value ?? 0f;
                float cardW = Mathf.Max(140f, _stashDigestRt.rect.width);
                float cardH = Mathf.Max(36f, _stashDigestRt.rect.height);
                Vector2 rawTarget = baseAnchor + new Vector2(ox, oy);
                float clampedX = Mathf.Clamp(rawTarget.x, canvasRect.xMin + 12f, Mathf.Max(canvasRect.xMin + 12f, canvasRect.xMax - cardW - 12f));
                float clampedY = Mathf.Clamp(rawTarget.y, canvasRect.yMin + 12f, Mathf.Max(canvasRect.yMin + 12f, canvasRect.yMax - cardH - 12f));
                Vector2 targetStashPos = new Vector2(clampedX, clampedY);
                if (!_hasStashAnchoredPos || (_lastStashAnchoredPos - targetStashPos).sqrMagnitude > AnchoredPosDiffThresholdSqr)
                {
                    _stashDigestRt.anchoredPosition = targetStashPos;
                    _lastStashAnchoredPos = targetStashPos;
                    _hasStashAnchoredPos = true;
                }
            }
        }

        // 2. 野怪三选一战前胜率徽标（只要存在任意悬浮/打开/锁定的详情卡、或开背包/模态弹窗即自动避让隐藏，杜绝遮挡词条与卡名）
        var monsters = _latestState?.Monsters;
        bool showMonster = ClientLifecycleDecisionMath.ShouldShowMonsterWinRateBadges(
            featureEnabled: IsMonsterWinRateFeatureEnabled(),
            storageOpen: storageOpen,
            storageMoving: storageMoving,
            anyTooltipVisibleOrLocked: anyTooltipOpen,
            modalBlocked: modalBlocked,
            monsterCount: monsters?.Count ?? 0);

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
            var view = _monsterBadges[i];
            if (view == null) continue;
            view.PillHovered = false;
            view.PopoverHovered = false;
            view.ClickPinned = false;
            if (view.DetailPopoverGo != null && view.DetailPopoverGo.activeSelf)
            {
                view.DetailPopoverGo.SetActive(false);
            }
            if (view.Root != null && view.Root.activeSelf)
            {
                view.Root.SetActive(false);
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

        string questSig = AdvisorHudCore.ComputeMonsterQuestSignature(monster);
        bool canMore = !monster.Frozen && monster.Samples < AdvisorHudCore.MaxMonsterSamples;
        bool needRedraw = !view.HasRenderedOnce
            || view.LastRenderedSamples != monster.Samples
            || view.LastRenderedWins != monster.Wins
            || view.LastRenderedLosses != monster.Losses
            || view.LastRenderedDraws != monster.Draws
            || view.LastRenderedFrozen != monster.Frozen
            || view.LastRenderedBusy != busy
            || !string.Equals(view.LastRenderedQuestSig, questSig, StringComparison.Ordinal)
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
            view.LastRenderedQuestSig = questSig;

            double pct = AdvisorHudCore.NormalizeWinRatePercent(monster.WinRate, monster.Wins, monster.Samples);
            Color rateColor = pct >= 65.0
                ? NativeUguiFactory.ColEmeraldText
                : (pct >= 45.0 ? NativeUguiFactory.ColGold : NativeUguiFactory.ColErrorText);

            view.HeadlineText.text = AdvisorHudCore.FormatMonsterCompactPillText(monster, richText: true);
            view.HeadlineText.color = rateColor;
            view.SublineText.text = AdvisorHudCore.FormatMonsterDetailPopoverText(monster);
            bool hasQuestGold = AdvisorHudCore.HasLikelyCompletingQuest(monster);
            view.Border.color = hasQuestGold
                ? NativeUguiFactory.ColGold
                : (monster.Frozen
                    ? NativeUguiFactory.ColDefaultPillBorder
                    : (pct >= 65.0 ? new Color(0.32f, 0.86f, 0.56f, 0.92f) : (pct >= 45.0 ? NativeUguiFactory.ColGold : NativeUguiFactory.ColDangerBorder)));

            if (view.MoreBtn?.Root != null)
            {
                view.MoreBtn.Root.SetActive(canMore);
                if (canMore)
                {
                    view.MoreBtn.Button.interactable = !busy;
                    int nextSamples = AdvisorHudCore.GetNextMonsterSampleTier(monster.Samples);
                    view.MoreBtn.Label.text = busy ? "采样中..." : $"+ 追加至 {nextSamples} 场";
                }
            }

            if (view.DetailPopoverGo != null && view.DetailPopoverGo.activeSelf && view.DetailPopoverRt != null)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(view.DetailPopoverRt);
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
        if (float.IsNaN(worldPos.x) || float.IsNaN(worldPos.y) || float.IsNaN(worldPos.z)
            || float.IsInfinity(worldPos.x) || float.IsInfinity(worldPos.y) || float.IsInfinity(worldPos.z))
        {
            return false;
        }
        Vector3 sp = cam.WorldToScreenPoint(worldPos);
        if (sp.z <= 0.1f || float.IsNaN(sp.x) || float.IsNaN(sp.y) || float.IsInfinity(sp.x) || float.IsInfinity(sp.y))
        {
            return false;
        }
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

    internal static bool IsHoverPreviewFeatureEnabled()
        => BazaarLauncherPlugin.AdvisorShowHoverPreviewCurve == null || BazaarLauncherPlugin.AdvisorShowHoverPreviewCurve.Value;

    internal static bool IsTooltipTriggerChainFeatureEnabled()
        => BazaarLauncherPlugin.AdvisorShowTooltipTriggerChain == null || BazaarLauncherPlugin.AdvisorShowTooltipTriggerChain.Value;

    private static bool GetConfiguredLogScale()
        => BazaarLauncherPlugin.AdvisorCurveLogScale != null && BazaarLauncherPlugin.AdvisorCurveLogScale.Value;

    internal static int GetConfiguredWindowSeconds()
        => AdvisorHudCore.SanitizeWindowSeconds(BazaarLauncherPlugin.AdvisorCurveWindowSeconds?.Value ?? 30);

    private static bool IsInActiveRun()
    {
        try
        {
            if (!GameInspector.IsActiveInRunState(GameInspector.GetActiveSceneName(), GameInspector.GetAppStateName()))
            {
                return false;
            }
            object curState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetDataRun() == null || curState == null) return false;
            return !GameInspector.IsEndOfRunAppStateName(curState.GetType().Name);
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

    private static string TryFindFirstPlayerStashItemInstanceId()
    {
        try
        {
            var entities = GameInspector.GetDataEntities();
            if (entities == null) return string.Empty;
            foreach (DictionaryEntry kv in entities)
            {
                object cardObj = kv.Value;
                if (IsStrictlyPlayerStashItemCard(cardObj))
                {
                    string iid = GameInspector.GetMember(cardObj, "InstanceId")?.ToString() ?? kv.Key?.ToString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(iid))
                        return iid.Trim();
                }
            }
        }
        catch { }
        return string.Empty;
    }

    private static bool IsInstanceIdInPlayerStash(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        try
        {
            var entities = GameInspector.GetDataEntities();
            if (entities == null) return false;
            foreach (DictionaryEntry kv in entities)
            {
                object cardObj = kv.Value;
                if (cardObj == null) continue;
                string iid = GameInspector.GetMember(cardObj, "InstanceId")?.ToString() ?? kv.Key?.ToString() ?? string.Empty;
                if (string.Equals(iid, instanceId, StringComparison.OrdinalIgnoreCase))
                {
                    return IsStrictlyPlayerStashItemCard(cardObj);
                }
            }
        }
        catch { }
        return false;
    }

    internal static bool TriggerHoverPreviewFromDriver(string instanceId, string candidateType)
    {
        var inst = Instance;
        if (inst == null || !inst._moduleActive || !inst._wasInRun) return false;

        var st = inst._latestState;
        string resolvedId = instanceId?.Trim() ?? string.Empty;
        string resolvedType = candidateType?.Trim() ?? string.Empty;

        bool requestedStash = string.Equals(resolvedType, "StashItem", StringComparison.OrdinalIgnoreCase)
            || string.Equals(resolvedType, "stash", StringComparison.OrdinalIgnoreCase)
            || string.Equals(resolvedType, "bag", StringComparison.OrdinalIgnoreCase);

        if (requestedStash)
        {
            resolvedType = "StashItem";
            if (string.IsNullOrEmpty(resolvedId))
            {
                resolvedId = TryFindFirstPlayerStashItemInstanceId();
            }
        }
        else
        {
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

            // S029：若未在商店候选命中但目标卡属于己方背包物品（或未传 ID 且背包正打开），自动走 StashItem 通道
            if (string.IsNullOrEmpty(resolvedId) && ReadIsStorageOpen())
            {
                resolvedId = TryFindFirstPlayerStashItemInstanceId();
                if (!string.IsNullOrEmpty(resolvedId))
                {
                    resolvedType = "StashItem";
                }
            }
            else if (!string.IsNullOrEmpty(resolvedId) && string.IsNullOrEmpty(resolvedType) && IsInstanceIdInPlayerStash(resolvedId))
            {
                resolvedType = "StashItem";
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
            ["stashHintCount"] = inst?._renderedStashHintCount ?? 0,
            ["combatControlVisible"] = inst?._combatControlGo != null && inst._combatControlGo.activeInHierarchy,
            ["combatTimer"] = inst != null
                ? AdvisorHudCore.FormatCombatTimer(inst._combatClockRunning ? (inst._combatSimMs / 1000.0 + inst._combatSubFrameSec) : inst._combatFrozenSeconds)
                : "0:00.00",
            ["combatSpeed"] = AdvisorHudCore.FormatCombatSpeedLabel(CombatPatch.GetDisplayCombatSpeed()),
            ["combatPaused"] = ReadIsGamePaused(),
            ["activePreviewSummary"] = previewSummary,
            ["activePreviewCandidateType"] = prev != null && prev.Ok ? (prev.CandidateType ?? string.Empty) : string.Empty,
            ["activePreviewActionKind"] = prev != null && prev.Ok ? (prev.ActionKind ?? string.Empty) : string.Empty,
            ["activePreviewActionNote"] = prev != null && prev.Ok ? (prev.ActionNote ?? string.Empty) : string.Empty,
            ["tooltipFooterVisible"] = tooltipFooterVisible,
        };
    }

    // ── 右下角战斗计时 / 倍速 / 暂停控制栏逻辑与原版事件时钟 ─────────────────

    private static void EnsureCombatControlConfigBound()
    {
        if (_combatControlConfigBound) return;
        var cfgFile = BazaarLauncherPlugin.AdvisorHudEnabled?.ConfigFile;
        if (cfgFile == null) return;
        _combatControlConfigBound = true;
        try
        {
            _cfgShowCombatControlPanel = cfgFile.Bind(
                "AdvisorHud",
                "ShowCombatControlPanel",
                true,
                "在局内右下角常驻显示 LKI 风格战斗计时器与倍速/暂停控制面板");
            _cfgCombatControlOffsetX = cfgFile.Bind(
                "AdvisorHud",
                "CombatControlPanelOffsetX",
                0f,
                "右下角战斗计时与倍速控制面板横向偏移（像素）");
            _cfgCombatControlOffsetY = cfgFile.Bind(
                "AdvisorHud",
                "CombatControlPanelOffsetY",
                0f,
                "右下角战斗计时与倍速控制面板纵向偏移（像素）");
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CombatAdvisorHud.BindCombatControlConfig", ex);
        }
    }

    private static bool IsCombatControlPanelFeatureEnabled()
    {
        EnsureCombatControlConfigBound();
        return _cfgShowCombatControlPanel == null || _cfgShowCombatControlPanel.Value;
    }

    internal static bool GetCombatControlPanelEnabled() => IsCombatControlPanelFeatureEnabled();

    internal static void SetCombatControlPanelEnabled(bool enabled)
    {
        EnsureCombatControlConfigBound();
        if (_cfgShowCombatControlPanel != null)
        {
            _cfgShowCombatControlPanel.Value = enabled;
        }
        BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
    }

    /// <summary>
    /// 供原版设置页「大盗扎 → 预览与军师 → 一键重置 HUD 拖拽位置」调用，统一复位全部 4 组军师 HUD 坐标。
    /// </summary>
    internal static void ResetAllHudPositions()
    {
        EnsureCombatControlConfigBound();
        if (_cfgCombatControlOffsetX != null) _cfgCombatControlOffsetX.Value = 0f;
        if (_cfgCombatControlOffsetY != null) _cfgCombatControlOffsetY.Value = 0f;
        BazaarLauncherPlugin.ResetAdvisorHudOffsets();
        MainThreadDispatcher.Enqueue(() =>
        {
            var inst = Instance;
            if (inst == null) return;
            inst.ApplyCurvePanelOffsetsToRects();
            inst.ApplyCombatControlPanelOffset();
            inst._hasStashAnchoredPos = false;
            for (int i = 0; i < inst._monsterBadges.Length; i++)
            {
                if (inst._monsterBadges[i] != null) inst._monsterBadges[i].HasAnchoredPos = false;
            }
        });
    }

    private Vector2 GetCombatControlPanelOffset()
    {
        EnsureCombatControlConfigBound();
        return new Vector2(
            _cfgCombatControlOffsetX?.Value ?? 0f,
            _cfgCombatControlOffsetY?.Value ?? 0f);
    }

    private void SetCombatControlPanelOffset(Vector2 off, bool save)
    {
        EnsureCombatControlConfigBound();
        if (_cfgCombatControlOffsetX != null) _cfgCombatControlOffsetX.Value = off.x;
        if (_cfgCombatControlOffsetY != null) _cfgCombatControlOffsetY.Value = off.y;
        ApplyCombatControlPanelOffset();
        if (save) BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
    }

    private void ApplyCombatControlPanelOffset()
    {
        if (_combatControlRt == null) return;
        Vector2 off = GetCombatControlPanelOffset();
        float baseX = -16f;
        float baseY = 14f;
        _combatControlRt.anchoredPosition = new Vector2(
            Mathf.Clamp(baseX + off.x, -1720f, -4f),
            Mathf.Clamp(baseY + off.y, 4f, 960f));
    }

    private void SubscribeCombatClockEvents()
    {
        if (_combatEventsSubscribed) return;
        if (_eventsCombatStartedField == null || _eventsCombatEndedField == null || _eventsCombatSimFrameField == null)
        {
            return;
        }
        if (_eventVoidAddListenerMethod == null || _eventIntAddListenerMethod == null)
        {
            return;
        }

        try
        {
            _onCombatStartedHandler ??= OnCombatStartedEvent;
            _onCombatEndedHandler ??= OnCombatEndedEvent;
            _onCombatSimFrameHandler ??= OnCombatSimFrameAdvancedEvent;

            object evStart = _eventsCombatStartedField.GetValue(null);
            object evEnd = _eventsCombatEndedField.GetValue(null);
            object evFrame = _eventsCombatSimFrameField.GetValue(null);

            if (evStart != null) _eventVoidAddListenerMethod.Invoke(evStart, new object[] { _onCombatStartedHandler, _tickerComp });
            if (evEnd != null) _eventVoidAddListenerMethod.Invoke(evEnd, new object[] { _onCombatEndedHandler, _tickerComp });
            if (evFrame != null) _eventIntAddListenerMethod.Invoke(evFrame, new object[] { _onCombatSimFrameHandler, _tickerComp });
            _combatEventsSubscribed = evStart != null && evEnd != null && evFrame != null;
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CombatAdvisorHud.SubscribeCombatClockEvents", ex);
        }
    }

    private void UnsubscribeCombatClockEvents()
    {
        if (!_combatEventsSubscribed) return;
        _combatEventsSubscribed = false;
        try
        {
            object evStart = _eventsCombatStartedField?.GetValue(null);
            object evEnd = _eventsCombatEndedField?.GetValue(null);
            object evFrame = _eventsCombatSimFrameField?.GetValue(null);

            if (evStart != null && _onCombatStartedHandler != null) _eventVoidRemoveListenerMethod?.Invoke(evStart, new object[] { _onCombatStartedHandler });
            if (evEnd != null && _onCombatEndedHandler != null) _eventVoidRemoveListenerMethod?.Invoke(evEnd, new object[] { _onCombatEndedHandler });
            if (evFrame != null && _onCombatSimFrameHandler != null) _eventIntRemoveListenerMethod?.Invoke(evFrame, new object[] { _onCombatSimFrameHandler });
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CombatAdvisorHud.UnsubscribeCombatClockEvents", ex);
        }
    }

    private void ResetCombatClock()
    {
        _combatClockRunning = false;
        _combatSimMs = 0;
        _combatSubFrameSec = 0f;
        _combatFrozenSeconds = 0.0;
        _lastRenderedTimerHundredths = -1L;
    }

    private void OnCombatStartedEvent()
    {
        _combatClockRunning = true;
        _combatSimMs = 0;
        _combatSubFrameSec = 0f;
        _combatFrozenSeconds = 0.0;
        _lastRenderedTimerHundredths = -1L;
    }

    private void OnCombatSimFrameAdvancedEvent(int deltaMs)
    {
        if (!_combatClockRunning)
        {
            _combatClockRunning = true;
            _combatSimMs = 0;
        }
        _combatSimMs += deltaMs > 0 ? deltaMs : 50;
        _combatSubFrameSec = 0f;
    }

    private void OnCombatEndedEvent()
    {
        _combatClockRunning = false;
        _combatSubFrameSec = 0f;
        _combatFrozenSeconds = _combatSimMs / 1000.0;
        _lastRenderedTimerHundredths = -1L;
        ReleaseUserCombatPauseIfNeeded();
    }

    private void TickCombatControlPanel(bool inCombat, bool tooltipLocked)
    {
        if (_combatControlGo == null) return;

        bool show = _wasInRun && IsHudMasterEnabled() && IsCombatControlPanelFeatureEnabled() && !tooltipLocked;
        if (_combatControlGo.activeSelf != show)
        {
            _combatControlGo.SetActive(show);
        }

        // 若未在战斗中但残留手动暂停标志，自动兜底释放，防止切回商店后 TimeScale 卡 0
        if (!inCombat && !_combatClockRunning && _userPausedViaControlPanel)
        {
            ReleaseUserCombatPauseIfNeeded();
        }

        // 若原版事件未成功挂载，兜底跟随 Data.IsInCombat 启停计时
        if (!_combatEventsSubscribed)
        {
            if (inCombat && !_combatClockRunning)
            {
                OnCombatStartedEvent();
            }
            else if (!inCombat && _combatClockRunning)
            {
                OnCombatEndedEvent();
            }
        }

        if (!show) return;

        float curSpeed = CombatPatch.GetDisplayCombatSpeed();
        bool isPaused = ReadIsGamePaused();

        // 实时推进子帧插值（暂停时立即冻结；支持 0.5× 慢放到 8× 极速；有原版 50ms 帧事件时限制在单帧 49ms 内平滑过渡）
        if (_combatClockRunning && !isPaused)
        {
            float effSpeed = Mathf.Clamp(curSpeed, 0.25f, 8f);
            float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0f, 0.1f);
            if (_combatEventsSubscribed)
            {
                _combatSubFrameSec = Mathf.Min(_combatSubFrameSec + dt * effSpeed, 0.049f);
            }
            else
            {
                _combatFrozenSeconds += dt * effSpeed;
            }
        }

        double displaySec = _combatClockRunning
            ? (_combatEventsSubscribed ? (_combatSimMs / 1000.0 + _combatSubFrameSec) : _combatFrozenSeconds)
            : _combatFrozenSeconds;

        long hundredths = displaySec <= 0.0 ? 0L : (long)Math.Floor(displaySec * 100.0 + 1e-6);
        Color timerCol = isPaused
            ? AdvisorHudCore.ColLkiDotGold
            : (displaySec >= 30.0 ? AdvisorHudCore.ColCombatTimerSandstorm : AdvisorHudCore.ColCombatTimerIdle);

        if (!_hasRenderedCombatControlOnce || hundredths != _lastRenderedTimerHundredths || timerCol != _lastRenderedTimerColor)
        {
            _lastRenderedTimerHundredths = hundredths;
            _lastRenderedTimerColor = timerCol;
            if (_combatTimerText != null)
            {
                _combatTimerText.text = "<mspace=0.58em>" + AdvisorHudCore.FormatCombatTimer(displaySec) + "</mspace>";
                _combatTimerText.color = timerCol;
            }
        }

        int speedTenths = Mathf.Clamp(Mathf.RoundToInt(curSpeed * 10f), 5, 50);
        if (!_hasRenderedCombatControlOnce || speedTenths != _lastRenderedSpeedTenths)
        {
            _lastRenderedSpeedTenths = speedTenths;
            if (_combatSpeedText != null)
            {
                _combatSpeedText.text = AdvisorHudCore.FormatCombatSpeedLabel(curSpeed);
                _combatSpeedText.color = speedTenths < 9
                    ? new Color(0.45f, 0.86f, 1.0f, 1f)
                    : (speedTenths > 11 ? AdvisorHudCore.ColLkiDotGold : AdvisorHudCore.ColCombatTimerIdle);
            }
        }

        bool canTogglePause = inCombat || _combatClockRunning || isPaused;
        if (!_hasRenderedCombatControlOnce || isPaused != _lastRenderedPausedState || canTogglePause != _lastRenderedPauseInteractable)
        {
            _lastRenderedPausedState = isPaused;
            _lastRenderedPauseInteractable = canTogglePause;
            if (_combatPauseBtn != null) _combatPauseBtn.interactable = canTogglePause;

            if (_combatPauseBarsGo != null) _combatPauseBarsGo.SetActive(!isPaused);
            if (_combatResumeGlyphText != null) _combatResumeGlyphText.gameObject.SetActive(isPaused);

            Color barCol = canTogglePause
                ? AdvisorHudCore.ColCombatTimerIdle
                : new Color(AdvisorHudCore.ColCombatTimerIdle.r, AdvisorHudCore.ColCombatTimerIdle.g, AdvisorHudCore.ColCombatTimerIdle.b, 0.36f);
            if (_combatPauseBarLeft != null) _combatPauseBarLeft.color = barCol;
            if (_combatPauseBarRight != null) _combatPauseBarRight.color = barCol;
        }

        _hasRenderedCombatControlOnce = true;
    }

    private void OnCombatSpeedCycleClicked()
    {
        float cur = CombatPatch.GetDisplayCombatSpeed();
        float next = AdvisorHudCore.GetNextCombatSpeedStep(cur);
        CombatPatch.SetManualUiSpeed(next);
        _lastRenderedSpeedTenths = -1;
    }

    private void OnCombatSpeedResetClicked()
    {
        CombatPatch.SetManualUiSpeed(1f);
        _lastRenderedSpeedTenths = -1;
    }

    private void OnCombatPauseToggleClicked()
    {
        bool currentlyPaused = ReadIsGamePaused();
        bool inCombat = ReadIsInCombat() || _combatClockRunning;
        if (!currentlyPaused && !inCombat)
        {
            return;
        }

        bool nextPaused = !currentlyPaused;
        if (SetGamePausedSafe(nextPaused))
        {
            _userPausedViaControlPanel = nextPaused;
            _hasRenderedCombatControlOnce = false;
        }
    }

    private void ReleaseUserCombatPauseIfNeeded()
    {
        if (!_userPausedViaControlPanel) return;
        _userPausedViaControlPanel = false;
        if (ReadIsGamePaused())
        {
            SetGamePausedSafe(false);
        }
    }

    // ── #8 安全只读判定（锁卡、次级 Tooltip、严格己方卡牌归属）─────────────────

    private static bool HasAnyLockedTooltipControllersSafe()
    {
        try
        {
            object parent = _getDataTooltipParent != null
                ? _getDataTooltipParent()
                : _dataTooltipParentProp?.GetValue(null);
            if (parent == null || (parent is UnityEngine.Object uo && !uo)) return false;
            if (_callTooltipParentHasLocked != null) return _callTooltipParentHasLocked(parent);
            return _tooltipParentHasLockedMethod?.Invoke(parent, null) is bool b && b;
        }
        catch { return false; }
    }

    private static bool IsPrimaryTooltipOpenSafe()
    {
        try
        {
            object parent = _getDataTooltipParent != null
                ? _getDataTooltipParent()
                : _dataTooltipParentProp?.GetValue(null);
            if (parent == null || (parent is UnityEngine.Object uo && !uo)) return false;
            if (_getTooltipParentIsVisible != null && _getTooltipParentIsVisible(parent)) return true;
            if (_getTooltipParentIsDisplayed != null && _getTooltipParentIsDisplayed(parent)) return true;
            if (_getTooltipParentIsVisible == null && _tooltipParentIsVisibleProp?.GetValue(parent) is bool v && v) return true;
            if (_getTooltipParentIsDisplayed == null && _tooltipParentIsDisplayedProp?.GetValue(parent) is bool d && d) return true;
        }
        catch { }
        return false;
    }

    private static bool IsTooltipControllerLocked(Component ctrlComp)
    {
        if (!ctrlComp) return false;
        try
        {
            if (_getTooltipIsLocked != null) return _getTooltipIsLocked(ctrlComp);
            return _tooltipIsLockedProp?.GetValue(ctrlComp) is bool b && b;
        }
        catch { return false; }
    }

    private static bool IsSecondaryTooltipController(Component ctrlComp)
    {
        if (!ctrlComp) return false;
        try
        {
            if (string.Equals(ctrlComp.gameObject.name, "SecondaryCardTooltipController", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            object primary = _getTooltipPrimaryCtrl != null
                ? _getTooltipPrimaryCtrl(ctrlComp)
                : _tooltipPrimaryCtrlProp?.GetValue(ctrlComp);
            return primary != null && (!(primary is UnityEngine.Object puo) || puo);
        }
        catch { return false; }
    }

    internal static bool IsStrictlyPlayerOwnedBoardCard(object cardObj)
    {
        if (cardObj == null) return false;
        try
        {
            // 1. 严格要求 Owner 非空（直接拦截 MonsterBoardTooltip -> CardPreviewBase.SetUp 的合成预览卡及商店/遭遇卡）
            object owner = GameInspector.GetMember(cardObj, "Owner");
            if (owner == null) return false;

            // 2. 优先按引用比对当前局 Player；否则读取整型 ECombatantId（彻底消除对敌方 IPlayer 的 Enum.ToString() 反射）
            object run = GameInspector.GetDataRun();
            object runPlayer = run != null ? GameInspector.GetMember(run, "Player") : null;
            if (runPlayer == null || !ReferenceEquals(owner, runPlayer))
            {
                Type ownerType = owner.GetType();
                if (!ReferenceEquals(ownerType, _cachedOwnerCombatantType))
                {
                    _cachedOwnerCombatantType = ownerType;
                    _getOwnerCombatantIdInt = CompileEnumOrIntMemberGetter(ownerType, "CombatantId");
                }
                if (_getOwnerCombatantIdInt != null)
                {
                    if (_getOwnerCombatantIdInt(owner) != (int)ECombatantId.Player) return false;
                }
                else
                {
                    object cidObj = GameInspector.GetMember(owner, "CombatantId");
                    if (cidObj is not ECombatantId cid || cid != ECombatantId.Player) return false;
                }
            }

            // 3. 仅允许 Item 与 Skill 类型（拒绝 CombatEncounter / PvpEncounter / EventEncounter / EncounterStep）
            object typeVal = GameInspector.GetMember(cardObj, "Type");
            if (typeVal is ECardType ct)
            {
                if (ct != ECardType.Item && ct != ECardType.Skill) return false;
            }

            // 4. 校验 Section 非背包区（物品卡必须非 Stash；技能卡 Section 可能为 null/Hand，由后续精确 InstanceId 兜底）
            object secObj = GameInspector.GetMember(cardObj, "Section");
            if (secObj is EInventorySection sec && sec == EInventorySection.Stash)
            {
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// S029（Rule F 双端同构契约锚点）：严格判定卡牌为「己方玩家持有 + Item 类型 + 位于背包（Stash）」。
    /// 复用缓存编译委托零高频反射，严格隔离商店卡、敌方卡、技能卡与场上 Hand 卡。
    /// </summary>
    private static bool IsStrictlyPlayerStashItemCard(object cardObj)
    {
        if (cardObj == null) return false;
        try
        {
            // 1. 必须归属己方玩家（拦截无主商店/事件卡及敌方卡）
            object owner = GameInspector.GetMember(cardObj, "Owner");
            if (owner == null) return false;

            object run = GameInspector.GetDataRun();
            object runPlayer = run != null ? GameInspector.GetMember(run, "Player") : null;
            if (runPlayer == null || !ReferenceEquals(owner, runPlayer))
            {
                Type ownerType = owner.GetType();
                if (!ReferenceEquals(ownerType, _cachedOwnerCombatantType))
                {
                    _cachedOwnerCombatantType = ownerType;
                    _getOwnerCombatantIdInt = CompileEnumOrIntMemberGetter(ownerType, "CombatantId");
                }
                if (_getOwnerCombatantIdInt != null)
                {
                    if (_getOwnerCombatantIdInt(owner) != (int)ECombatantId.Player) return false;
                }
                else
                {
                    object cidObj = GameInspector.GetMember(owner, "CombatantId");
                    if (cidObj is not ECombatantId cid || cid != ECombatantId.Player) return false;
                }
            }

            // 2. 必须为 Item 类型（排除 Skill / Encounter 等）
            object typeVal = GameInspector.GetMember(cardObj, "Type");
            if (typeVal is ECardType ct)
            {
                if (ct != ECardType.Item) return false;
            }
            else if (!string.Equals(typeVal?.ToString(), "Item", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 3. 必须位于 Stash 背包区
            object secObj = GameInspector.GetMember(cardObj, "Section");
            if (secObj is EInventorySection sec)
            {
                return sec == EInventorySection.Stash;
            }
            return string.Equals(secObj?.ToString(), "Stash", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool ReadIsGamePaused()
    {
        try
        {
            object gsm = _getGsmInstance != null ? _getGsmInstance() : _gsmInstanceProp?.GetValue(null);
            if (gsm == null || (gsm is UnityEngine.Object uo && !uo)) return false;
            if (_getGsmGamePaused != null) return _getGsmGamePaused(gsm);
            return _gsmGamePausedProp?.GetValue(gsm) is bool b && b;
        }
        catch { return false; }
    }

    private static bool SetGamePausedSafe(bool paused)
    {
        try
        {
            object gsm = _getGsmInstance != null ? _getGsmInstance() : _gsmInstanceProp?.GetValue(null);
            if (gsm == null || (gsm is UnityEngine.Object uo && !uo)) return false;
            if (_callGsmPauseOrUnpause != null)
            {
                _callGsmPauseOrUnpause(gsm, paused);
                return true;
            }
            if (_gsmPauseOrUnpauseMethod != null)
            {
                _gsmPauseOrUnpauseMethod.Invoke(gsm, new object[] { paused });
                return true;
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CombatAdvisorHud.SetGamePausedSafe", ex);
        }
        return false;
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

    private static bool ReadIsModalOverlayBlockingWorldOverlays()
    {
        try
        {
            object bmObj = _getBoardMgrInstance != null ? _getBoardMgrInstance() : _boardMgrInstanceProp?.GetValue(null);
            if (bmObj is BoardManager bm && bm != null && (bm.DialogOpen || bm.IsRecapViewOpen))
            {
                return true;
            }
        }
        catch { }

        try
        {
            var nd = TheBazaar.Data.NewDayTransitionController;
            if (nd != null && nd.IsActive)
            {
                return true;
            }
        }
        catch { }

        try
        {
            TheBazaar.PopupManager pm = TheBazaar.AppFramework.Services.Get<TheBazaar.PopupManager>();
            if (pm != null && (pm.IsAnyPopupOpen || pm.IsSettingsOpen))
            {
                return true;
            }
        }
        catch { }

        return false;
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

    private static Func<object, object> CompileInstanceObjectGetter(Type declaringType, PropertyInfo prop)
    {
        if (declaringType == null || prop == null || prop.GetMethod == null) return null;
        try
        {
            var p = Expression.Parameter(typeof(object), "inst");
            return Expression.Lambda<Func<object, object>>(
                Expression.Convert(Expression.Property(Expression.Convert(p, declaringType), prop), typeof(object)), p).Compile();
        }
        catch { return null; }
    }

    private static Func<object, bool> CompileInstanceNoArgBoolCall(Type declaringType, MethodInfo method)
    {
        if (declaringType == null || method == null || method.ReturnType != typeof(bool)) return null;
        try
        {
            var p = Expression.Parameter(typeof(object), "inst");
            return Expression.Lambda<Func<object, bool>>(
                Expression.Call(Expression.Convert(p, declaringType), method), p).Compile();
        }
        catch { return null; }
    }

    private static Action<object, bool> CompileInstanceOneBoolAction(Type declaringType, MethodInfo method)
    {
        if (declaringType == null || method == null) return null;
        try
        {
            var p = Expression.Parameter(typeof(object), "inst");
            var b = Expression.Parameter(typeof(bool), "val");
            return Expression.Lambda<Action<object, bool>>(
                Expression.Call(Expression.Convert(p, declaringType), method, b), p, b).Compile();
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

    internal static object ReadTooltipCurrentCard(object tooltipCtrl)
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
