using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BazaarModSdk;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BazaarLauncher.Core;

/// <summary>
/// 服务端 Mod 清单、自定义 PNG 卡图资产（SHA-256 增量下载）、四层中文词典与活跃对局视觉绑定的联机自动同步客户端。
/// 本地缓存路径：BepInEx/config/BazaarModCache/
/// </summary>
internal sealed partial class ModContentSyncClient
{
    public sealed class MultiEnchantmentEntry
    {
        public string[] All = Array.Empty<string>();
        public string[] AllZh = Array.Empty<string>();
        public string TitlePrefixRich = string.Empty;
        public string[] ExtraLinesZh = Array.Empty<string>();
        public string CompactBadgeText = string.Empty;
        public bool IsCompactLayout = false;
    }

    /// <summary>盲盒商店单张货架卡最小脱敏提示（仅暴露尺寸、品阶与售价，绝不泄露卡名与正文）。</summary>
    public sealed class BlindBoxCardHint
    {
        public string Size { get; set; } = "Medium";
        public string Tier { get; set; } = "Bronze";
        public int BuyPrice { get; set; }
    }

    /// <summary>
    /// /api/mods/active-bindings 下发的「领域舞台表现层」不可变只读快照（100% 向后兼容旧服务端）。
    /// </summary>
    public sealed class RealmStageSnapshot
    {
        private static readonly string[] EmptyStringArray = Array.Empty<string>();
        private static readonly Dictionary<string, BlindBoxCardHint> EmptyHintsMap = new(StringComparer.OrdinalIgnoreCase);

        public static readonly RealmStageSnapshot Empty = new(
            EmptyStringArray,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            EmptyHintsMap,
            handLockedUntilPvp: false,
            handLockedBannerZh: string.Empty,
            openingLagBurstMs: 0,
            stageBannerZh: string.Empty,
            signature: string.Empty);

        private readonly HashSet<string> _effectSet;
        private readonly HashSet<string> _blindBoxSet;

        public IReadOnlyList<string> ActiveStageEffects { get; }
        public IReadOnlyCollection<string> BlindBoxInstanceIds => _blindBoxSet;
        public IReadOnlyDictionary<string, BlindBoxCardHint> BlindBoxHints { get; }
        public bool HandLockedUntilPvp { get; }
        public string HandLockedBannerZh { get; }
        public int OpeningLagBurstMs { get; }
        public string StageBannerZh { get; }
        public string Signature { get; }

        public bool IsEmpty => ActiveStageEffects.Count == 0
            && _blindBoxSet.Count == 0
            && !HandLockedUntilPvp
            && OpeningLagBurstMs <= 0
            && string.IsNullOrEmpty(StageBannerZh);

        public RealmStageSnapshot(
            IReadOnlyList<string> activeStageEffects,
            HashSet<string> blindBoxInstanceIds,
            IReadOnlyDictionary<string, BlindBoxCardHint> blindBoxHints,
            bool handLockedUntilPvp,
            string handLockedBannerZh,
            int openingLagBurstMs,
            string stageBannerZh,
            string signature)
        {
            ActiveStageEffects = activeStageEffects ?? EmptyStringArray;
            _effectSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < ActiveStageEffects.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(ActiveStageEffects[i]))
                {
                    _effectSet.Add(ActiveStageEffects[i].Trim());
                }
            }
            _blindBoxSet = blindBoxInstanceIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            BlindBoxHints = blindBoxHints ?? EmptyHintsMap;
            HandLockedUntilPvp = handLockedUntilPvp;
            HandLockedBannerZh = handLockedBannerZh ?? string.Empty;
            OpeningLagBurstMs = Math.Max(0, Math.Min(10000, openingLagBurstMs));
            StageBannerZh = stageBannerZh ?? string.Empty;
            Signature = signature ?? string.Empty;
        }

        public bool HasEffect(string effectId)
            => !string.IsNullOrWhiteSpace(effectId) && _effectSet.Contains(effectId.Trim());

        public bool IsBlindBoxInstance(string instanceId)
            => !string.IsNullOrWhiteSpace(instanceId) && _blindBoxSet.Contains(instanceId.Trim());

        public bool TryGetBlindBoxHint(string instanceId, out BlindBoxCardHint hint)
        {
            hint = null;
            if (string.IsNullOrWhiteSpace(instanceId)) return false;
            return BlindBoxHints.TryGetValue(instanceId.Trim(), out hint) && hint != null;
        }
    }

    private static volatile RealmStageSnapshot _realmStageSnapshot = RealmStageSnapshot.Empty;

    /// <summary>当前线程安全只读「领域舞台表现层」快照（无活跃对局或旧服务端时恒为 <see cref="RealmStageSnapshot.Empty"/>）。</summary>
    public static RealmStageSnapshot CurrentRealmStage => _realmStageSnapshot;

    /// <summary>领域舞台快照变更事件（始终在锁外触发，供 RealmStageOverlayModule 等零侵入表现层订阅）。</summary>
    public static event Action<RealmStageSnapshot> RealmStageChanged;

    internal RealmStageSnapshot ActiveStageSnapshot => _realmStageSnapshot;

    internal static bool IsBlindBoxInstanceActive(string instanceId)
        => _realmStageSnapshot.IsBlindBoxInstance(instanceId);

    internal static RealmStageSnapshot ParseRealmStageSnapshot(JObject root)
    {
        if (root == null) return RealmStageSnapshot.Empty;

        JToken effectsTok = root["activeStageEffects"] ?? root["ActiveStageEffects"];
        JToken blindIdsTok = root["blindBoxInstanceIds"] ?? root["BlindBoxInstanceIds"];
        JToken blindHintsTok = root["blindBoxHints"] ?? root["BlindBoxHints"];
        JToken handLockTok = root["handLockedUntilPvp"] ?? root["HandLockedUntilPvp"];
        JToken handBannerTok = root["handLockedBannerZh"] ?? root["HandLockedBannerZh"];
        JToken lagMsTok = root["openingLagBurstMs"] ?? root["OpeningLagBurstMs"];
        JToken stageBannerTok = root["stageBannerZh"] ?? root["StageBannerZh"];

        // 100% 向后兼容旧服务端：完全不含任意领域舞台字段时直接返回 Empty，零分配
        if (effectsTok == null
            && blindIdsTok == null
            && blindHintsTok == null
            && handLockTok == null
            && handBannerTok == null
            && lagMsTok == null
            && stageBannerTok == null)
        {
            return RealmStageSnapshot.Empty;
        }

        var effectsList = new List<string>();
        var effectDedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (effectsTok is JArray effArr)
        {
            for (int i = 0; i < effArr.Count; i++)
            {
                string eff = effArr[i]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(eff) && effectDedup.Add(eff))
                {
                    effectsList.Add(eff);
                }
            }
        }

        var blindIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (blindIdsTok is JArray blindArr)
        {
            for (int i = 0; i < blindArr.Count; i++)
            {
                string iid = blindArr[i]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(iid))
                {
                    blindIds.Add(iid);
                }
            }
        }

        var blindHints = new Dictionary<string, BlindBoxCardHint>(StringComparer.OrdinalIgnoreCase);
        if (blindHintsTok is JObject hintsObj)
        {
            foreach (var prop in hintsObj.Properties())
            {
                string key = prop.Name?.Trim();
                if (string.IsNullOrEmpty(key) || prop.Value is not JObject ho) continue;
                string sizeRaw = ((string)(ho["size"] ?? ho["Size"]))?.Trim();
                string normSize = NormalizeCardSizeToken(sizeRaw) ?? "Medium";
                string tierRaw = ((string)(ho["tier"] ?? ho["Tier"]))?.Trim();
                string normTier = NormalizeBlindBoxTierToken(tierRaw);
                int buyPrice = Math.Max(0, (int?)(ho["buyPrice"] ?? ho["BuyPrice"] ?? ho["price"] ?? ho["Price"]) ?? 0);
                blindHints[key] = new BlindBoxCardHint
                {
                    Size = normSize,
                    Tier = normTier,
                    BuyPrice = buyPrice,
                };
            }
        }

        bool handLocked = handLockTok != null && handLockTok.Type == JTokenType.Boolean
            ? handLockTok.Value<bool>()
            : ((bool?)handLockTok ?? false);
        string handBanner = ((string)handBannerTok)?.Trim() ?? string.Empty;
        int lagMs = 0;
        if (lagMsTok != null && lagMsTok.Type != JTokenType.Null)
        {
            try { lagMs = Math.Max(0, Math.Min(10000, lagMsTok.Value<int>())); } catch { lagMs = 0; }
        }
        string stageBanner = ((string)stageBannerTok)?.Trim() ?? string.Empty;

        if (effectsList.Count == 0
            && blindIds.Count == 0
            && !handLocked
            && lagMs <= 0
            && string.IsNullOrEmpty(stageBanner))
        {
            return RealmStageSnapshot.Empty;
        }

        string sig = BuildRealmStageSignature(effectsList, blindIds, blindHints, handLocked, handBanner, lagMs, stageBanner);
        return new RealmStageSnapshot(
            effectsList.ToArray(),
            blindIds,
            blindHints,
            handLocked,
            handBanner,
            lagMs,
            stageBanner,
            sig);
    }

    private static string NormalizeBlindBoxTierToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Bronze";
        string s = raw.Trim();
        if (s.Equals("Bronze", StringComparison.OrdinalIgnoreCase) || s == "0") return "Bronze";
        if (s.Equals("Silver", StringComparison.OrdinalIgnoreCase) || s == "1") return "Silver";
        if (s.Equals("Gold", StringComparison.OrdinalIgnoreCase) || s == "2") return "Gold";
        if (s.Equals("Diamond", StringComparison.OrdinalIgnoreCase) || s == "3") return "Diamond";
        if (s.Equals("Legendary", StringComparison.OrdinalIgnoreCase) || s == "4") return "Legendary";
        return "Bronze";
    }

    private static string BuildRealmStageSignature(
        List<string> effects,
        HashSet<string> blindIds,
        Dictionary<string, BlindBoxCardHint> hints,
        bool handLocked,
        string handBanner,
        int lagMs,
        string stageBanner)
    {
        var sb = new StringBuilder(192);
        sb.Append("RS|");
        if (effects != null && effects.Count > 0)
        {
            var sortedEff = effects.ToArray();
            Array.Sort(sortedEff, StringComparer.OrdinalIgnoreCase);
            AppendSigStringArray(sb, sortedEff);
        }
        else
        {
            sb.Append("E0;");
        }

        if (blindIds != null && blindIds.Count > 0)
        {
            var sortedIds = new string[blindIds.Count];
            blindIds.CopyTo(sortedIds);
            Array.Sort(sortedIds, StringComparer.OrdinalIgnoreCase);
            sb.Append("B").Append(sortedIds.Length).Append('[');
            for (int i = 0; i < sortedIds.Length; i++)
            {
                string id = sortedIds[i];
                AppendSigStr(sb, id);
                if (hints != null && hints.TryGetValue(id, out var h) && h != null)
                {
                    AppendSigStr(sb, h.Size);
                    AppendSigStr(sb, h.Tier);
                    sb.Append(h.BuyPrice).Append(';');
                }
            }
            sb.Append("];");
        }
        else
        {
            sb.Append("B0;");
        }

        sb.Append(handLocked ? '1' : '0').Append(';');
        AppendSigStr(sb, handBanner);
        sb.Append(lagMs).Append(';');
        AppendSigStr(sb, stageBanner);
        return ComputeSha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static string FormatBlindBoxHintSummaryZh(BlindBoxCardHint hint)
    {
        if (hint == null) return "买下后翻正揭晓真实效果";
        string sizeZh = hint.Size switch
        {
            "Small" => "小型（1格）",
            "Large" => "大型（3格）",
            _ => "中型（2格）",
        };
        string tierZh = hint.Tier switch
        {
            "Silver" => "白银",
            "Gold" => "黄金",
            "Diamond" => "钻石",
            "Legendary" => "传奇",
            _ => "青铜",
        };
        return hint.BuyPrice > 0
            ? $"尺寸：{sizeZh} · 品阶：{tierZh} · 售价：{hint.BuyPrice} 金币"
            : $"尺寸：{sizeZh} · 品阶：{tierZh}";
    }

    private static string FormatBlindBoxHintSummaryEn(BlindBoxCardHint hint)
    {
        if (hint == null) return "Revealed after purchase.";
        string sizeEn = string.IsNullOrWhiteSpace(hint.Size) ? "Medium" : hint.Size;
        string tierEn = string.IsNullOrWhiteSpace(hint.Tier) ? "Bronze" : hint.Tier;
        return hint.BuyPrice > 0
            ? $"Size: {sizeEn} · Tier: {tierEn} · Price: {hint.BuyPrice}g"
            : $"Size: {sizeEn} · Tier: {tierEn}";
    }

    private static string BuildBlindBoxTooltipSignature(RealmStageSnapshot snap)
    {
        if (snap == null || snap.BlindBoxInstanceIds.Count == 0) return string.Empty;
        var sortedIds = new string[snap.BlindBoxInstanceIds.Count];
        int idx = 0;
        foreach (string id in snap.BlindBoxInstanceIds)
        {
            sortedIds[idx++] = id;
        }
        Array.Sort(sortedIds, StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder(64 + sortedIds.Length * 48);
        sb.Append("BB").Append(sortedIds.Length).Append('|');
        for (int i = 0; i < sortedIds.Length; i++)
        {
            string id = sortedIds[i];
            AppendSigStr(sb, id);
            if (snap.TryGetBlindBoxHint(id, out var h))
            {
                AppendSigStr(sb, h.Size);
                AppendSigStr(sb, h.Tier);
                sb.Append(h.BuyPrice).Append(';');
            }
        }
        return sb.ToString();
    }

    private bool ApplyBlindBoxTooltipOverridesLocked(RealmStageSnapshot snap)
    {
        string nextBlindSig = BuildBlindBoxTooltipSignature(snap);
        if (string.Equals(_lastBlindBoxTooltipSignature, nextBlindSig, StringComparison.Ordinal))
        {
            return false;
        }

        DisposeHandlesLocked(_syncedBlindBoxTooltipHandles);
        _lastBlindBoxTooltipSignature = nextBlindSig;

        if (string.IsNullOrEmpty(nextBlindSig))
        {
            return true;
        }

        var l10nReg = BazaarLauncherPlugin.Host?.LocalizationRegistry;
        if (l10nReg != null)
        {
            foreach (string instId in snap.BlindBoxInstanceIds)
            {
                if (string.IsNullOrWhiteSpace(instId)) continue;
                snap.TryGetBlindBoxHint(instId, out var hint);
                var ov = new CardTextOverride
                {
                    ModId = "sys_realm_stage",
                    InstanceId = instId,
                    CustomCardId = "sys_realm_stage:blindbox:" + instId,
                    Locale = "zh-CN",
                    Title = "神秘盲盒",
                    TitleEn = "Mystery Blind Box",
                    Description = "神秘盲盒：仅可见尺寸与品阶，买下后翻正揭晓",
                    DescriptionEn = "Mystery Blind Box: only size and tier are visible until purchased.",
                    ActiveTooltips = new[] { "神秘盲盒：仅可见尺寸与品阶，买下后翻正揭晓" },
                    ActiveTooltipsEn = new[] { "Mystery Blind Box: only size and tier are visible until purchased." },
                    PassiveTooltips = new[] { FormatBlindBoxHintSummaryZh(hint) },
                    PassiveTooltipsEn = new[] { FormatBlindBoxHintSummaryEn(hint) },
                    ExtraDisplayTags = new[] { "神秘盲盒" },
                    ReplaceTags = true,
                    ClearQuests = true,
                    IsCustomBorrowShell = true,
                    Priority = 900,
                };
                _syncedBlindBoxTooltipHandles.Add(l10nReg.RegisterCardTextOverride(ov));
            }
        }
        return true;
    }

    private static void RaiseRealmStageChangedSafe(RealmStageSnapshot snapshot)
    {
        var handlers = RealmStageChanged;
        if (handlers == null) return;
        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<RealmStageSnapshot>)d)?.Invoke(snapshot);
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[ModSync] RealmStageChanged 回调异常: " + ex.Message);
            }
        }
    }

    private void UpdateRealmStageSideband(JObject root, long expectedGeneration)
    {
        RealmStageSnapshot next = ParseRealmStageSnapshot(root);
        bool stageChanged;
        bool blindTooltipsChanged;
        lock (_sync)
        {
            if (!IsSyncGenerationCurrent(expectedGeneration)) return;
            var prev = _realmStageSnapshot;
            stageChanged = !string.Equals(prev.Signature, next.Signature, StringComparison.Ordinal);
            if (stageChanged)
            {
                _realmStageSnapshot = next;
            }
            blindTooltipsChanged = ApplyBlindBoxTooltipOverridesLocked(next);
        }

        if (blindTooltipsChanged)
        {
            try { BazaarLauncherPlugin.Host?.LocalizationRegistry?.NotifyLocaleReloaded("realm-stage-blindbox"); } catch { }
            MainThreadDispatcher.Enqueue(() =>
            {
                try { BazaarLauncher.Modules.VanillaRuntimeHotpathPatches.InvalidateTooltipCaches(); } catch { }
                try { BazaarLauncher.Modules.VanillaRuntimeHotpathPatches.RefreshMultiEnchantmentViewsOnMainThread(); } catch { }
            });
        }

        if (stageChanged)
        {
            RaiseRealmStageChangedSafe(next);
        }
    }

    /// <summary>清空当前领域舞台快照与盲盒 Tooltip 覆盖句柄（离局、回主大厅、切服、登出或空响应时调用）。</summary>
    internal void ClearRealmStageSnapshot(string reason = "clear")
    {
        bool hadStage;
        bool hadBlindHandles;
        lock (_sync)
        {
            hadStage = !_realmStageSnapshot.IsEmpty || !string.IsNullOrEmpty(_realmStageSnapshot.Signature);
            _realmStageSnapshot = RealmStageSnapshot.Empty;
            hadBlindHandles = _syncedBlindBoxTooltipHandles.Count > 0 || !string.IsNullOrEmpty(_lastBlindBoxTooltipSignature);
            DisposeHandlesLocked(_syncedBlindBoxTooltipHandles);
            _lastBlindBoxTooltipSignature = string.Empty;
        }

        if (hadBlindHandles)
        {
            try { BazaarLauncherPlugin.Host?.LocalizationRegistry?.NotifyLocaleReloaded("realm-stage-clear:" + reason); } catch { }
            MainThreadDispatcher.Enqueue(() =>
            {
                try { BazaarLauncher.Modules.VanillaRuntimeHotpathPatches.InvalidateTooltipCaches(); } catch { }
            });
        }

        if (hadStage)
        {
            RaiseRealmStageChangedSafe(RealmStageSnapshot.Empty);
        }
    }

    private static volatile Dictionary<string, MultiEnchantmentEntry> _multiEnchantments
        = new Dictionary<string, MultiEnchantmentEntry>(StringComparer.Ordinal);
    private static volatile string _lastMultiEnchantSignature = string.Empty;
    public static int CurrentMaxEnchantmentSlots { get; private set; } = 1;
    public static bool HasAnyMultiEnchantments => _multiEnchantments.Count > 0;

    public static bool TryGetMultiEnchantment(string instanceId, out MultiEnchantmentEntry entry)
    {
        entry = null;
        if (string.IsNullOrEmpty(instanceId)) return false;
        var map = _multiEnchantments;
        return map != null && map.Count > 0 && map.TryGetValue(instanceId, out entry) && entry != null;
    }

    private static string[] ReadNonEmptyStrings(JArray arr)
    {
        if (arr == null || arr.Count == 0) return Array.Empty<string>();
        var list = new List<string>(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            string s = arr[i]?.ToString();
            if (!string.IsNullOrEmpty(s)) list.Add(s);
        }
        return list.Count > 0 ? list.ToArray() : Array.Empty<string>();
    }

    /// <summary>判断视觉/文案绑定是否属于系统内置海克斯（兼容 sys_hextech / system.hextech / hex_* 前缀）。</summary>
    internal static bool IsSystemHextechBinding(string modId, string customId)
        => IsSystemBuiltinModId(modId)
           || IsSystemBuiltinBindingKey(customId)
           || string.Equals(modId, "system.hextech", StringComparison.OrdinalIgnoreCase)
           || (!string.IsNullOrEmpty(customId) && customId.StartsWith("hex_", StringComparison.OrdinalIgnoreCase));

    internal static string BuildMultiEnchantmentSignature(
        int maxSlots,
        Dictionary<string, MultiEnchantmentEntry> map)
    {
        int safeSlots = Math.Max(1, Math.Min(64, maxSlots));
        int count = map?.Count ?? 0;
        if (safeSlots <= 1 && count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(64 + count * 192);
        sb.Append("MS").Append(safeSlots).Append('|').Append(count).Append(';');
        if (count > 0)
        {
            var keys = new string[count];
            map.Keys.CopyTo(keys, 0);
            Array.Sort(keys, StringComparer.Ordinal);
            for (int i = 0; i < keys.Length; i++)
            {
                string k = keys[i];
                AppendSigStr(sb, k);
                if (!map.TryGetValue(k, out var entry) || entry == null)
                {
                    sb.Append("null;");
                    continue;
                }
                AppendSigStringArray(sb, entry.All);
                AppendSigStringArray(sb, entry.AllZh);
                AppendSigStr(sb, entry.TitlePrefixRich);
                AppendSigStringArray(sb, entry.ExtraLinesZh);
                AppendSigStr(sb, entry.CompactBadgeText);
                sb.Append(entry.IsCompactLayout ? '1' : '0').Append('\n');
            }
        }
        return ComputeSha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static string UpdateMultiEnchantmentSideband(JObject root)
    {
        if (root == null) return BuildMultiEnchantmentSignature(CurrentMaxEnchantmentSlots, _multiEnchantments);
        if (root["maxEnchantmentSlots"] is JValue maxSlotsVal && maxSlotsVal.Type == JTokenType.Integer)
        {
            int maxSlots = maxSlotsVal.Value<int>();
            CurrentMaxEnchantmentSlots = Math.Max(1, Math.Min(64, maxSlots));
        }

        // Bug-08 侧信道加固：仅当响应显式包含 extraEnchantments 对象时才更新缓存；
        // 若命中降级/旧端点回退响应缺少该字段，完整保留已有副附魔缓存，杜绝副附魔突然隐身。
        if (root["extraEnchantments"] is not JObject eeObj)
        {
            return BuildMultiEnchantmentSignature(CurrentMaxEnchantmentSlots, _multiEnchantments);
        }

        var next = new Dictionary<string, MultiEnchantmentEntry>(StringComparer.Ordinal);
        foreach (var prop in eeObj.Properties())
        {
            if (prop.Value is not JObject itemObj) continue;
            var all = ReadNonEmptyStrings(itemObj["all"] as JArray);
            var allZh = ReadNonEmptyStrings(itemObj["allZh"] as JArray);
            string prefix = itemObj["titlePrefixRich"]?.ToString() ?? string.Empty;
            var lines = ReadNonEmptyStrings(itemObj["extraLinesZh"] as JArray);
            string compactBadge = itemObj["compactBadgeText"]?.ToString() ?? string.Empty;
            bool isCompact = itemObj["isCompactLayout"]?.Value<bool>() ?? (all.Length >= 5);
            if (!string.IsNullOrEmpty(prefix) || lines.Length > 0)
            {
                next[prop.Name] = new MultiEnchantmentEntry
                {
                    All = all,
                    AllZh = allZh,
                    TitlePrefixRich = prefix,
                    ExtraLinesZh = lines,
                    CompactBadgeText = compactBadge,
                    IsCompactLayout = isCompact,
                };
            }
        }
        _multiEnchantments = next;
        return BuildMultiEnchantmentSignature(CurrentMaxEnchantmentSlots, next);
    }

    internal sealed class ServerModEntry
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = "1.0.0";
        public string Author { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Scope { get; set; } = "multiplayer-safe";
        public bool Enabled { get; set; } = true;
        public int CustomCardCount { get; set; }
        public int CustomEventCount { get; set; }
        public int AssetCount { get; set; }
        public bool IsVisualOnly { get; set; }
        public int HeroPortraitCount { get; set; }
        public int CardPatchCount { get; set; }
    }

    internal sealed class ServerCustomContentItem
    {
        public string ModId { get; set; } = string.Empty;
        public string CustomId { get; set; } = string.Empty;
        public string StandaloneTemplateId { get; set; } = string.Empty;
        public string BaseVisualTemplateId { get; set; } = string.Empty;
        public string CardType { get; set; } = "Item";
        public string Size { get; set; } = "Medium";
        public string NameZh { get; set; } = string.Empty;
        public string DescZh { get; set; } = string.Empty;
        public string ArtSha256 { get; set; } = string.Empty;
        public string LocalArtPath { get; set; } = string.Empty;
    }

    private sealed class ObservedJsonResponse
    {
        public bool Ok;
        public int StatusCode;
        public string Body = string.Empty;
        public string Error = string.Empty;
        public string ETag = string.Empty;
        public bool NotModified;
        public string GameDataETag = string.Empty;
    }

    private readonly object _sync = new();
    private readonly List<IDisposable> _syncedVisualHandles = new();
    private readonly List<IDisposable> _syncedActiveBindingHandles = new();
    private readonly List<IDisposable> _syncedSystemActiveBindingHandles = new();
    private readonly List<IDisposable> _syncedRoomBundleVisualHandles = new();
    private readonly List<IDisposable> _syncedRoomBundleTextHandles = new();
    private readonly List<IDisposable> _syncedCardTextHandles = new();
    private readonly List<IDisposable> _syncedBlindBoxTooltipHandles = new();
    private string _lastBlindBoxTooltipSignature = string.Empty;
    private List<ServerModEntry> _serverMods = new();
    private readonly List<IDisposable> _syncedReplayBindingHandles = new();
    private readonly List<IDisposable> _syncedSystemReplayBindingHandles = new();
    private List<ServerCustomContentItem> _customContents = new();
    // 零借壳架构：仅追踪已同步自定义卡/技能/事件的独立模板 ID（standaloneTemplateId / 兼容回退 templateId）
    private HashSet<string> _globalTrackedTemplateIds = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _roomTrackedTemplateIds = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _activeTrackedTemplateIds = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _activeSystemTrackedTemplateIds = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _trackedTemplateIds = new(StringComparer.OrdinalIgnoreCase);
    private long _syncGeneration;
    private long _roomBundleSyncEpoch;
    private CancellationTokenSource _serverSyncCts;
    private int _activeBindingsInFlight;
    private int _activeBindingsResyncQueued;
    private long _lastAutoBindingsTickMs;
    private long _lastRevSyncTickMs;
    private long _lastEnchantSyncTickMs;
    private string _lastVisualBindingsRev = string.Empty;
    private string _lastRequestedRev = string.Empty;
    private string _pendingObservedRev = string.Empty;
    private int _revResyncScheduled;
    private int _enchantResyncScheduled;
    private int _activeBindingsConsecutiveFailures;
    private int _activeBindingsRetryScheduled;
    private volatile bool _hasAnyTrackedTemplates;
    private string _lastObservedGameDataEtag = string.Empty;
    internal const int MaxActiveBindingsRetryAttempts = 5;
    internal int RevSyncThrottleWindowMs { get; set; } = 1500;
    internal int MultiEnchantRevThrottleWindowMs { get; set; } = 120;
    internal int ActiveBindingsRetryBaseDelayMs { get; set; } = 500;
    internal int ActiveBindingsRetryMaxDelayMs { get; set; } = 8000;
    internal int ActiveBindingsConsecutiveFailures => Volatile.Read(ref _activeBindingsConsecutiveFailures);
    internal bool HasAnyTrackedTemplates => _hasAnyTrackedTemplates;

    /// <summary>
    /// 计算 /api/mods/active-bindings 瞬时失败后的指数退避等待毫秒数（默认 500 → 1000 → 2000 → 4000 → 8000ms）。
    /// </summary>
    internal static int ComputeActiveBindingsRetryDelayMs(
        int consecutiveFailures,
        int baseDelayMs = 500,
        int maxDelayMs = 8000)
    {
        if (consecutiveFailures <= 0) return 0;
        int safeBase = Math.Max(10, baseDelayMs);
        int safeMax = Math.Max(safeBase, maxDelayMs);
        int shift = Math.Min(consecutiveFailures - 1, 12);
        long delay = (long)safeBase << shift;
        return (int)Math.Min(safeMax, delay);
    }

    /// <summary>仅对瞬时网络抖动、超时、限流与 5xx 服务端异常自动重试；取消或 4xx 业务错误不盲目刷服。</summary>
    internal static bool ShouldRetryActiveBindingsFailure(int statusCode, bool isCancelled)
    {
        if (isCancelled) return false;
        return statusCode == 0 || statusCode == 408 || statusCode == 429 || statusCode >= 500;
    }
    // 兼容历史测试反射入口名；语义已完全收敛为独立模板集合
    internal bool HasAnyDonorTemplates => _hasAnyTrackedTemplates;
    internal string LastObservedGameDataEtag => _lastObservedGameDataEtag;
    private string _lastModSetHash = string.Empty;
    private string _lastOverlaySha256 = string.Empty;
    private string _lastSyncSummary = "尚未同步";
    private DateTime _lastSyncUtc;

    // P2-02：按端点路径缓存最近一次服务端 ETag（按服务器基址自动隔离），供 If-None-Match 命中 304 早退
    private readonly Dictionary<string, string> _endpointEtags = new(StringComparer.OrdinalIgnoreCase);
    private string _etagServerScope = string.Empty;
    private int _lastManifestEnabledMods;
    private int _lastManifestTotalModCount;
    private int _lastManifestCustomContentCount;
    private int _lastManifestVisualBindingCount;
    private int _lastManifestDownloadedPngs;

    // P2-02：按当前 visual bindings revision 记忆已确认的“原版壳卡”实例 ID，彻底消灭每 250ms 重复全量轮询
    private readonly HashSet<string> _checkedVanillaInstances = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingProbeInstanceIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _inFlightProbeInstanceIds = new(StringComparer.OrdinalIgnoreCase);
    private string _checkedVanillaRev = string.Empty;

    // 性能优化：目录缓存、视觉/文案句柄签名去重与资产磁盘元数据缓存（免重算 SHA-256）
    private sealed class VerifiedAssetCacheEntry
    {
        public string Path;
        public long Length;
        public long LastWriteTicks;
    }

    private static readonly ConcurrentDictionary<(string CacheRoot, string NormalizedUrl), string> _serverCacheDirCache = new();
    private static string _cachedSharedAssetsRoot;
    private static string _cachedSharedAssetsDir;
    private readonly ConcurrentDictionary<string, VerifiedAssetCacheEntry> _verifiedAssetCache = new(StringComparer.OrdinalIgnoreCase);
    private string _lastAppliedManifestSignature = string.Empty;
    private string _lastAppliedActiveSignature = string.Empty;
    private bool _lastActiveBindingsSystemOnly;

    /// <summary>
    /// 严格判断视觉/文案绑定是否属于系统内置海克斯玩法（仅放行 ModId="sys_hextech" 或 "sys_hextech:" 前缀，绝不放行泛化 sys_*）。
    /// 当玩家关闭 AcceptServerMods 时仅屏蔽第三方服务器 Mod，仍零闪断保留系统自带海克斯玩法绑定。
    /// </summary>
    internal static bool IsSystemBuiltinModId(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId)) return false;
        return string.Equals(modId.Trim(), "sys_hextech", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>判断是否为官方内置历史版本覆盖层（与海克斯严格隔离，不混入 IsSystemHextechBinding）。</summary>
    internal static bool IsSystemHistoricalModId(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId)) return false;
        return string.Equals(modId.Trim(), "sys_historical_overlay", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSystemBuiltinBindingKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return key.Trim().StartsWith("sys_hextech:", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSystemHistoricalBindingKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return key.Trim().StartsWith("sys_historical_overlay:", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSystemBuiltinBindingObject(JObject bo, string keyHint)
    {
        if (bo == null) return false;
        string modId = (string)(bo["modId"] ?? bo["ModId"]);
        if (IsSystemBuiltinModId(modId) || IsSystemHistoricalModId(modId)) return true;
        string cid = (string)(bo["customId"] ?? bo["customCardId"] ?? bo["id"] ?? bo["visualBindingId"]);
        if (IsSystemBuiltinBindingKey(cid) || IsSystemHistoricalBindingKey(cid)) return true;
        string iid = (string)(bo["instanceId"] ?? bo["InstanceId"]);
        if (IsSystemBuiltinBindingKey(iid) || IsSystemHistoricalBindingKey(iid)) return true;
        if (IsSystemBuiltinBindingKey(keyHint) || IsSystemHistoricalBindingKey(keyHint)) return true;
        return false;
    }

    private static bool IsSystemBuiltinVisual(CardVisualBinding v)
        => v != null && (IsSystemBuiltinModId(v.ModId)
            || IsSystemHistoricalModId(v.ModId)
            || IsSystemBuiltinBindingKey(v.CustomCardId)
            || IsSystemHistoricalBindingKey(v.CustomCardId)
            || IsSystemBuiltinBindingKey(v.InstanceId)
            || IsSystemHistoricalBindingKey(v.InstanceId)
            || IsSystemBuiltinBindingKey(v.TemplateId)
            || IsSystemHistoricalBindingKey(v.TemplateId));

    private static bool IsSystemBuiltinText(CardTextOverride t)
        => t != null && (IsSystemBuiltinModId(t.ModId)
            || IsSystemHistoricalModId(t.ModId)
            || IsSystemBuiltinBindingKey(t.CustomCardId)
            || IsSystemHistoricalBindingKey(t.CustomCardId)
            || IsSystemBuiltinBindingKey(t.InstanceId)
            || IsSystemHistoricalBindingKey(t.InstanceId)
            || IsSystemBuiltinBindingKey(t.TemplateId)
            || IsSystemHistoricalBindingKey(t.TemplateId));

    /// <summary>
    /// 关闭 AcceptServerMods 时同步卸载全部第三方服务器/房间/活跃/回放绑定，同时零闪断保留系统内置 sys_hextech:* 句柄，
    /// 杜绝网络失败或取消导致的旧第三方绑定残留，亦不破坏海克斯局内已有技能卡展示。
    /// </summary>
    internal void ClearThirdPartyServerModsKeepSystemActive()
    {
        bool hadAny;
        bool hadActiveCleared;
        lock (_sync)
        {
            hadActiveCleared = _syncedActiveBindingHandles.Count > 0 || _activeTrackedTemplateIds.Count > 0;
            hadAny = _syncedVisualHandles.Count > 0
                || _syncedCardTextHandles.Count > 0
                || _syncedRoomBundleVisualHandles.Count > 0
                || _syncedRoomBundleTextHandles.Count > 0
                || _syncedActiveBindingHandles.Count > 0
                || _syncedReplayBindingHandles.Count > 0
                || _serverMods.Count > 0
                || _customContents.Count > 0
                || _globalTrackedTemplateIds.Count > 0
                || _roomTrackedTemplateIds.Count > 0
                || _activeTrackedTemplateIds.Count > 0
                || !string.IsNullOrEmpty(_lastSyncedRoomModKey);
            DisposeHandlesLocked(_syncedVisualHandles);
            DisposeHandlesLocked(_syncedCardTextHandles);
            DisposeHandlesLocked(_syncedRoomBundleVisualHandles);
            DisposeHandlesLocked(_syncedRoomBundleTextHandles);
            DisposeHandlesLocked(_syncedActiveBindingHandles);
            DisposeHandlesLocked(_syncedReplayBindingHandles);
            _serverMods = new List<ServerModEntry>();
            _customContents = new List<ServerCustomContentItem>();
            _globalTrackedTemplateIds.Clear();
            _roomTrackedTemplateIds.Clear();
            _activeTrackedTemplateIds.Clear();
            RebuildTrackedTemplateIdsLocked();
            _lastSyncedRoomModKey = string.Empty;
            _lastAppliedManifestSignature = string.Empty;
            if (hadActiveCleared)
            {
                _lastAppliedActiveSignature = string.Empty;
                _lastVisualBindingsRev = string.Empty;
                _lastRequestedRev = string.Empty;
                _pendingObservedRev = string.Empty;
                ClearActiveBindingsEtagsLocked();
            }
        }
        if (hadAny)
        {
            NotifyVisualAndLocaleChanged("clear-third-party-server-mods");
            if (hadActiveCleared)
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    BazaarLauncher.Modules.CustomContentVisualModule.Instance?.ReapplyActiveVisualsOnMainThread();
                });
            }
        }
    }

    internal static ModContentSyncClient Instance { get; } = new();

    internal string LastModSetHash => _lastModSetHash;
    internal string LastOverlaySha256 => _lastOverlaySha256;
    internal string LastSyncSummary => _lastSyncSummary;
    internal DateTime LastSyncUtc => _lastSyncUtc;
    internal string LastVisualBindingsRev => _lastVisualBindingsRev;

    internal static string GetServerCacheDirForUrl(string baseUrl)
    {
        string cacheRoot = ModuleHost.CacheDirectory;
        string normalizedUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? string.Empty
            : baseUrl.Trim().TrimEnd('/').ToLowerInvariant();
        return _serverCacheDirCache.GetOrAdd((cacheRoot, normalizedUrl), static key =>
        {
            string urlKey = string.IsNullOrEmpty(key.NormalizedUrl)
                ? "default"
                : ComputeSha256Hex(Encoding.UTF8.GetBytes(key.NormalizedUrl)).Substring(0, 12);
            string dir = Path.Combine(key.CacheRoot, "srv_" + urlKey);
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        });
    }

    internal static string GetOverlayCachePathForUrl(string baseUrl)
        => Path.Combine(GetServerCacheDirForUrl(baseUrl), "custom_zh_overlay.json");

    internal string CurrentServerCacheDir => GetServerCacheDirForUrl(NameAuth.GetServerBaseUrl());

    /// <summary>D7-P1-02：与 BazaarHub 共享统一的按 SHA-256 内容寻址 CAS 资产池（BepInEx\config\BazaarModCache\assets\）。</summary>
    internal string SharedAssetsCacheDir
    {
        get
        {
            string cacheRoot = ModuleHost.CacheDirectory;
            if (_cachedSharedAssetsDir != null && string.Equals(_cachedSharedAssetsRoot, cacheRoot, StringComparison.Ordinal))
            {
                return _cachedSharedAssetsDir;
            }
            string dir = Path.Combine(cacheRoot, "assets");
            try { Directory.CreateDirectory(dir); } catch { }
            _cachedSharedAssetsRoot = cacheRoot;
            _cachedSharedAssetsDir = dir;
            return dir;
        }
    }

    internal string AssetsCacheDir => SharedAssetsCacheDir;

    internal string LegacyServerAssetsCacheDir => Path.Combine(CurrentServerCacheDir, "assets");

    internal string OverlayCachePath => Path.Combine(CurrentServerCacheDir, "custom_zh_overlay.json");

    internal long AdvanceSyncGenerationForTest() => Interlocked.Increment(ref _syncGeneration);
    internal bool IsSyncGenerationCurrent(long generation) => Volatile.Read(ref _syncGeneration) == generation;
    internal long AdvanceRoomBundleEpochForTest() => Interlocked.Increment(ref _roomBundleSyncEpoch);
    internal bool IsRoomBundleEpochCurrent(long epoch) => Volatile.Read(ref _roomBundleSyncEpoch) == epoch;

    private void RebuildTrackedTemplateIdsLocked()
    {
        var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in _globalTrackedTemplateIds) merged.Add(id);
        foreach (string id in _roomTrackedTemplateIds) merged.Add(id);
        foreach (string id in _activeTrackedTemplateIds) merged.Add(id);
        foreach (string id in _activeSystemTrackedTemplateIds) merged.Add(id);
        _trackedTemplateIds = merged;
        _hasAnyTrackedTemplates = merged.Count > 0;
    }

    private static string NormalizeGameDataEtag(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        if (s.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring(2).Trim();
        }
        return s.Trim('"').Trim();
    }

    private static string ExtractHeaderValue(HttpResponseMessage resp, string headerName)
    {
        if (resp == null || string.IsNullOrWhiteSpace(headerName)) return string.Empty;
        try
        {
            if (resp.Headers != null && resp.Headers.TryGetValues(headerName, out var vals))
            {
                foreach (string v in vals)
                {
                    if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
                }
            }
            if (resp.Content?.Headers != null && resp.Content.Headers.TryGetValues(headerName, out var cVals))
            {
                foreach (string v in cVals)
                {
                    if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
                }
            }
        }
        catch { }
        return string.Empty;
    }

    private static string ExtractResponseEtag(HttpResponseMessage resp)
    {
        if (resp?.Headers == null) return string.Empty;
        try
        {
            if (resp.Headers.ETag != null)
            {
                return resp.Headers.ETag.ToString();
            }
            return ExtractHeaderValue(resp, "ETag");
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 统一观测服务端下发的 X-GameData-ETag 响应头或 JSON gameDataEtag 字段；
    /// 一旦检测到动态 GameData.db.zip 变更即在主菜单后台触发 Data.EnsureGetStatic() 提前热刷，根治开局并发竞态。
    /// </summary>
    internal void ObserveGameDataEtag(string rawEtag, string source = "")
    {
        string normalized = NormalizeGameDataEtag(rawEtag);
        if (string.IsNullOrEmpty(normalized)) return;

        bool changed = false;
        bool initialObservation = false;
        lock (_sync)
        {
            EnsureEtagScopeLocked();
            if (string.Equals(_lastObservedGameDataEtag, normalized, StringComparison.Ordinal))
            {
                return;
            }
            initialObservation = string.IsNullOrEmpty(_lastObservedGameDataEtag);
            _lastObservedGameDataEtag = normalized;
            changed = true;
        }

        if (!changed) return;

        // 首次观测仅在游戏主循环已创建 JsonGameDataManager 后才预检（由 DataDownloader If-None-Match 零成本 304 核验）；
        // 后续任意变更一律立刻触发后台热刷
        if (!initialObservation || Modules.VanillaRuntimeHotpathPatches.IsStaticDataManagerCreated())
        {
            string tag = string.IsNullOrWhiteSpace(source) ? "etag-changed" : ("etag-changed:" + source.Trim());
            Modules.VanillaRuntimeHotpathPatches.TryTriggerStaticDataRefreshAsync(tag);
        }
    }

    internal void ObserveGameDataEtagFromResponse(HttpResponseMessage resp, string source = "")
    {
        if (resp == null) return;
        string headerEtag = ExtractHeaderValue(resp, "X-GameData-ETag");
        if (!string.IsNullOrEmpty(headerEtag))
        {
            ObserveGameDataEtag(headerEtag, source);
        }
    }

    internal void ObserveGameDataEtagFromJson(JObject root, string source = "")
    {
        if (root == null) return;
        string jsonEtag = (string)(root["gameDataEtag"] ?? root["GameDataEtag"]);
        if (!string.IsNullOrWhiteSpace(jsonEtag))
        {
            ObserveGameDataEtag(jsonEtag, source);
        }
    }

    private async Task<ObservedJsonResponse> SendJsonObserveGameDataEtagAsync(
        HttpMethod method,
        string relativePath,
        object payload = null,
        CancellationToken ct = default,
        string ifNoneMatch = null)
    {
        string baseUrl = NameAuth.GetServerBaseUrl();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new ObservedJsonResponse { Ok = false, StatusCode = 0, Error = "未配置自建服地址（ServerBase）" };
        }

        if (string.IsNullOrWhiteSpace(NameAuth.CurrentAccountId) && !string.IsNullOrWhiteSpace(NameAuth.CurrentAccessToken))
        {
            await NameAuth.EnsureAccountIdentityAsync(ct).ConfigureAwait(false);
        }

        string url = baseUrl + "/" + (relativePath ?? string.Empty).TrimStart('/');
        try
        {
            using var linked = HttpClientHub.CreateLinkedCts(ct);
            using var req = new HttpRequestMessage(method, url);
            NameAuth.ApplyAuthHeaders(req);

            if (!string.IsNullOrWhiteSpace(ifNoneMatch))
            {
                try { req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch.Trim()); } catch { }
            }

            if (payload != null)
            {
                string jsonBody = payload as string ?? JsonConvert.SerializeObject(payload);
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }
            else if (method == HttpMethod.Post || method == HttpMethod.Put)
            {
                req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            using var resp = await HttpClientHub.SharedClient.SendAsync(req, linked.Token).ConfigureAwait(false);
            int statusCode = (int)resp.StatusCode;
            bool notModified = resp.StatusCode == HttpStatusCode.NotModified;
            string responseEtag = ExtractResponseEtag(resp);
            string gdEtag = ExtractHeaderValue(resp, "X-GameData-ETag");
            if (!string.IsNullOrEmpty(gdEtag))
            {
                ObserveGameDataEtag(gdEtag, relativePath);
            }

            string body = notModified
                ? string.Empty
                : (resp.Content != null ? await resp.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty);

            return new ObservedJsonResponse
            {
                Ok = resp.IsSuccessStatusCode,
                NotModified = notModified,
                StatusCode = statusCode,
                ETag = responseEtag,
                GameDataETag = gdEtag,
                Body = body ?? string.Empty,
                Error = (resp.IsSuccessStatusCode || notModified) ? string.Empty : $"HTTP {statusCode}",
            };
        }
        catch (OperationCanceledException)
        {
            return new ObservedJsonResponse { Ok = false, StatusCode = 0, Error = "请求已取消或超时，请稍后重试" };
        }
        catch (Exception ex)
        {
            return new ObservedJsonResponse { Ok = false, StatusCode = 0, Error = "网络连接失败：" + ex.Message };
        }
    }

    /// <summary>
    /// 供 HistoricalCardIndexStore 统一复用的历史卡选配接口（GET / PUT /api/mods/history/selection），
    /// 自动复用 NameAuth 鉴权头、HttpClientHub 与 X-GameData-ETag 观测；离线/异常时静默返回 null。
    /// </summary>
    internal async Task<JObject> SendHistorySelectionRequestAsync(
        HttpMethod method,
        object payload = null,
        CancellationToken ct = default)
    {
        try
        {
            var resp = await SendJsonObserveGameDataEtagAsync(method, "/api/mods/history/selection", payload, ct).ConfigureAwait(false);
            if (!resp.Ok || string.IsNullOrWhiteSpace(resp.Body)) return null;
            return JObject.Parse(resp.Body);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>沙盒局热切历史版本后立即清 ETag 并强拉一轮 /api/mods/active-bindings，刷新局内文本、角标、任务与尺寸。</summary>
    internal async Task ForceResyncActiveBindingsAfterMutationAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            ClearActiveBindingsEtagsLocked();
            _lastAppliedActiveSignature = string.Empty;
        }
        try
        {
            await SyncActiveBindingsAsync(runId: null, ct: ct).ConfigureAwait(false);
        }
        catch { }
    }

    /// <summary>轻量探测 /healthz 响应头 X-GameData-ETag 与 JSON gameDataEtag，提前在主菜单完成动态 GameData.db 热刷。</summary>
    internal async Task ProbeHealthzGameDataEtagAsync(CancellationToken ct = default)
    {
        try
        {
            var resp = await SendJsonObserveGameDataEtagAsync(HttpMethod.Get, "/healthz", null, ct).ConfigureAwait(false);
            if (resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
            {
                var root = JObject.Parse(resp.Body);
                ObserveGameDataEtagFromJson(root, "/healthz");
            }
        }
        catch
        {
            // /healthz 探测静默容错，绝不影响主流程
        }
    }

    /// <summary>触发服务端 /api/mods/reload 并实时观测最新 X-GameData-ETag / gameDataEtag 以立刻热刷本地 GameData.db。</summary>
    internal async Task<(bool Ok, string Body, string Error)> ReloadServerModsAsync(CancellationToken ct = default)
    {
        var resp = await SendJsonObserveGameDataEtagAsync(HttpMethod.Post, "/api/mods/reload", new { }, ct).ConfigureAwait(false);
        if (resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
        {
            try
            {
                ObserveGameDataEtagFromJson(JObject.Parse(resp.Body), "/api/mods/reload");
            }
            catch { }
        }
        return (resp.Ok, resp.Body, resp.Error);
    }

    private (long Generation, CancellationToken Token) BeginNewServerSyncGeneration()
    {
        CancellationTokenSource oldCts;
        CancellationTokenSource nextCts = CancellationTokenSource.CreateLinkedTokenSource(HttpClientHub.ShutdownToken);
        long gen;
        lock (_sync)
        {
            gen = Interlocked.Increment(ref _syncGeneration);
            oldCts = _serverSyncCts;
            _serverSyncCts = nextCts;
        }
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
            try { oldCts.Dispose(); } catch { }
        }
        return (gen, nextCts.Token);
    }

    private CancellationToken GetCurrentServerSyncToken()
    {
        lock (_sync)
        {
            return _serverSyncCts != null ? _serverSyncCts.Token : HttpClientHub.ShutdownToken;
        }
    }

    internal IReadOnlyList<ServerModEntry> GetServerModsSnapshot()
    {
        lock (_sync)
        {
            return _serverMods.ToArray();
        }
    }

    internal IReadOnlyList<ServerCustomContentItem> GetCustomContentsSnapshot()
    {
        lock (_sync)
        {
            return _customContents.ToArray();
        }
    }

    /// <summary>触发后台全量异步同步（P0-29：单调 SyncGeneration + 独立 CTS，切服先取消旧任务绝不静默丢弃新服）。</summary>
    internal void TriggerFullSyncInBackground(bool forceDownload = false)
    {
        var (gen, syncCt) = BeginNewServerSyncGeneration();

        _ = Task.Run(async () =>
        {
            try
            {
                await SyncAllInternalAsync(forceDownload, gen, syncCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[ModSync] 后台同步异常: " + ex.Message);
            }
        });
    }

    private void EnsureEtagScopeLocked()
    {
        string curBase = NameAuth.GetServerBaseUrl() ?? string.Empty;
        if (!string.Equals(_etagServerScope, curBase, StringComparison.OrdinalIgnoreCase))
        {
            _etagServerScope = curBase;
            _endpointEtags.Clear();
            _checkedVanillaInstances.Clear();
            _pendingProbeInstanceIds.Clear();
            _inFlightProbeInstanceIds.Clear();
            _checkedVanillaRev = string.Empty;
            _lastRequestedRev = string.Empty;
            _pendingObservedRev = string.Empty;
            _lastObservedGameDataEtag = string.Empty;
            _multiEnchantments = new Dictionary<string, MultiEnchantmentEntry>(StringComparer.Ordinal);
            CurrentMaxEnchantmentSlots = 1;
            _lastMultiEnchantSignature = string.Empty;
            bool hadStageBeforeScopeReset = !_realmStageSnapshot.IsEmpty || !string.IsNullOrEmpty(_realmStageSnapshot.Signature);
            _realmStageSnapshot = RealmStageSnapshot.Empty;
            DisposeHandlesLocked(_syncedBlindBoxTooltipHandles);
            _lastBlindBoxTooltipSignature = string.Empty;
            if (hadStageBeforeScopeReset)
            {
                MainThreadDispatcher.Enqueue(() => RaiseRealmStageChangedSafe(RealmStageSnapshot.Empty));
            }
            Interlocked.Exchange(ref _activeBindingsConsecutiveFailures, 0);
            Interlocked.Exchange(ref _activeBindingsRetryScheduled, 0);
        }
    }

    private string TryGetCachedEtag(string endpointKey)
    {
        if (string.IsNullOrWhiteSpace(endpointKey)) return null;
        lock (_sync)
        {
            EnsureEtagScopeLocked();
            return _endpointEtags.TryGetValue(endpointKey, out string etag) && !string.IsNullOrWhiteSpace(etag)
                ? etag
                : null;
        }
    }

    private void StoreCachedEtag(string endpointKey, string etag)
    {
        if (string.IsNullOrWhiteSpace(endpointKey) || string.IsNullOrWhiteSpace(etag)) return;
        lock (_sync)
        {
            EnsureEtagScopeLocked();
            _endpointEtags[endpointKey] = etag.Trim();
        }
    }

    private void ClearActiveBindingsEtagsLocked()
    {
        if (_endpointEtags.Count == 0) return;
        var toRemove = new List<string>();
        foreach (string key in _endpointEtags.Keys)
        {
            if (key.StartsWith("/api/mods/active-bindings", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("/api/runs/", StringComparison.OrdinalIgnoreCase))
            {
                toRemove.Add(key);
            }
        }
        for (int i = 0; i < toRemove.Count; i++)
        {
            _endpointEtags.Remove(toRemove[i]);
        }
    }

    private void ConfirmProbedVanillaInstances(
        List<string> probedSnapshot,
        HashSet<string> boundInstanceIds,
        string confirmedRev,
        long expectedGeneration)
    {
        lock (_sync)
        {
            if (!IsSyncGenerationCurrent(expectedGeneration)) return;
            EnsureEtagScopeLocked();

            string effectiveRev = !string.IsNullOrWhiteSpace(confirmedRev) ? confirmedRev : _lastVisualBindingsRev;
            if (string.IsNullOrWhiteSpace(effectiveRev))
            {
                return;
            }

            if (!string.Equals(_checkedVanillaRev, effectiveRev, StringComparison.Ordinal))
            {
                _checkedVanillaInstances.Clear();
                _checkedVanillaRev = effectiveRev;
            }

            if (probedSnapshot == null || probedSnapshot.Count == 0) return;

            if (_checkedVanillaInstances.Count > 2048)
            {
                _checkedVanillaInstances.Clear();
            }

            for (int i = 0; i < probedSnapshot.Count; i++)
            {
                string instId = probedSnapshot[i];
                if (string.IsNullOrWhiteSpace(instId)) continue;
                if (boundInstanceIds != null && boundInstanceIds.Contains(instId)) continue;
                _checkedVanillaInstances.Add(instId);
            }
        }
    }

    /// <summary>D3-P1-13 + Bug 8 根治：由常驻 CloudGuard 响应头感知 X-Visual-Bindings-Rev 变更，节流触发活跃绑定同步；节流窗内收到新 rev 暂存并调度尾随补拉，绝不静默丢失。</summary>
    internal void NotifyVisualBindingsRevObserved(string observedRev)
    {
        if (string.IsNullOrWhiteSpace(observedRev)) return;
        string cleanRev = observedRev.Trim();

        long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        int baseThrottleMs = Math.Max(0, RevSyncThrottleWindowMs);
        bool isMultiEnchantContext = CurrentMaxEnchantmentSlots > 1 || HasAnyMultiEnchantments;
        int throttleMs = isMultiEnchantContext
            ? Math.Min(baseThrottleMs, Math.Max(0, MultiEnchantRevThrottleWindowMs))
            : baseThrottleMs;
        long prevMs = Interlocked.Read(ref _lastRevSyncTickMs);
        long elapsedMs = nowMs - prevMs;

        bool shouldTriggerNow = false;
        int trailingDelayMs = 0;
        long capturedGen = Volatile.Read(ref _syncGeneration);

        lock (_sync)
        {
            EnsureEtagScopeLocked();
            if (string.Equals(_lastVisualBindingsRev, cleanRev, StringComparison.Ordinal))
            {
                if (string.Equals(_pendingObservedRev, cleanRev, StringComparison.Ordinal))
                {
                    _pendingObservedRev = string.Empty;
                }
                return;
            }

            // 仅当收到未同步且未请求过的新 revision 时清空旧原版壳卡记忆，避免节流窗内重复清理
            if (!string.Equals(_lastRequestedRev, cleanRev, StringComparison.Ordinal))
            {
                _checkedVanillaInstances.Clear();
                _checkedVanillaRev = string.Empty;
            }

            if (throttleMs > 0 && elapsedMs >= 0 && elapsedMs < throttleMs)
            {
                _pendingObservedRev = cleanRev;
                long remain = throttleMs - elapsedMs + 30;
                trailingDelayMs = (int)Math.Min(Math.Max(remain, 50L), throttleMs + 50L);
            }
            else
            {
                // 仅推进请求去重字段 _lastRequestedRev，保留 _lastVisualBindingsRev 由服务端 200 回包权威更新，避免网络失败后静默跳过同 rev
                _lastRequestedRev = cleanRev;
                _pendingObservedRev = string.Empty;
                Interlocked.Exchange(ref _lastRevSyncTickMs, nowMs);
                shouldTriggerNow = true;
            }
        }

        if (shouldTriggerNow)
        {
            TriggerActiveBindingsSyncInBackground();
            return;
        }

        if (trailingDelayMs > 0 && Interlocked.CompareExchange(ref _revResyncScheduled, 1, 0) == 0)
        {
            CancellationToken syncCt = GetCurrentServerSyncToken();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(trailingDelayMs, syncCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref _revResyncScheduled, 0);
                    return;
                }

                bool fireTrailing = false;
                lock (_sync)
                {
                    Interlocked.Exchange(ref _revResyncScheduled, 0);
                    if (IsSyncGenerationCurrent(capturedGen)
                        && !string.IsNullOrWhiteSpace(_pendingObservedRev)
                        && !string.Equals(_pendingObservedRev, _lastVisualBindingsRev, StringComparison.Ordinal))
                    {
                        _lastRequestedRev = _pendingObservedRev;
                        _pendingObservedRev = string.Empty;
                        _checkedVanillaInstances.Clear();
                        _checkedVanillaRev = string.Empty;
                        Interlocked.Exchange(ref _lastRevSyncTickMs, DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond);
                        fireTrailing = true;
                    }
                }

                if (fireTrailing)
                {
                    TriggerActiveBindingsSyncInBackground();
                }
            });
        }
    }

    /// <summary>
    /// #355 漏洞 5 根治：当客户端收到 GameSimEventCardEnchanted 且处于多附魔局（或尚未完成首拉）时，
    /// 以极短防抖窗（100ms）主动合并补拉 /api/mods/active-bindings，消除 1500ms 长节流导致附魔瞬间误显“只剩 1 个新附魔”的盲窗。
    /// </summary>
    internal void NotifyCardEnchantedObserved(string instanceId = null)
    {
        bool shouldPull;
        lock (_sync)
        {
            EnsureEtagScopeLocked();
            shouldPull = CurrentMaxEnchantmentSlots > 1
                || HasAnyMultiEnchantments
                || string.IsNullOrEmpty(_lastVisualBindingsRev);
            if (!shouldPull) return;
            ClearActiveBindingsEtagsLocked();
        }

        const int debounceMs = 100;
        long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        long prevMs = Math.Max(
            Interlocked.Read(ref _lastEnchantSyncTickMs),
            Interlocked.Read(ref _lastRevSyncTickMs));
        long elapsedMs = nowMs - prevMs;

        if (elapsedMs >= 0 && elapsedMs < debounceMs)
        {
            if (Volatile.Read(ref _activeBindingsInFlight) != 0)
            {
                Interlocked.Exchange(ref _activeBindingsResyncQueued, 1);
                return;
            }
            long capturedGen = Volatile.Read(ref _syncGeneration);
            if (Interlocked.CompareExchange(ref _enchantResyncScheduled, 1, 0) == 0)
            {
                int delayMs = (int)Math.Min(Math.Max(debounceMs - elapsedMs + 15L, 30L), debounceMs + 30L);
                CancellationToken syncCt = GetCurrentServerSyncToken();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(delayMs, syncCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Exchange(ref _enchantResyncScheduled, 0);
                        return;
                    }
                    Interlocked.Exchange(ref _enchantResyncScheduled, 0);
                    if (!IsSyncGenerationCurrent(capturedGen)) return;
                    long fireMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                    Interlocked.Exchange(ref _lastEnchantSyncTickMs, fireMs);
                    Interlocked.Exchange(ref _lastRevSyncTickMs, fireMs);
                    TriggerActiveBindingsSyncInBackground();
                });
            }
            return;
        }

        Interlocked.Exchange(ref _lastEnchantSyncTickMs, nowMs);
        Interlocked.Exchange(ref _lastRevSyncTickMs, nowMs);
        TriggerActiveBindingsSyncInBackground();
    }

    /// <summary>P0-29：退出对局返回主大厅时清理局内活跃绑定、回放绑定与多附魔侧带快照，防止跨局残留。</summary>
    internal void OnReturnedToMainMenu()
    {
        bool hadAny;
        bool hadMultiEnchant;
        bool hadRealmStage;
        bool hadBlindBoxHandles;
        lock (_sync)
        {
            EnsureEtagScopeLocked();
            hadMultiEnchant = _multiEnchantments.Count > 0
                || CurrentMaxEnchantmentSlots > 1
                || !string.IsNullOrEmpty(_lastMultiEnchantSignature);
            hadRealmStage = !_realmStageSnapshot.IsEmpty || !string.IsNullOrEmpty(_realmStageSnapshot.Signature);
            hadBlindBoxHandles = _syncedBlindBoxTooltipHandles.Count > 0 || !string.IsNullOrEmpty(_lastBlindBoxTooltipSignature);
            hadAny = hadMultiEnchant
                || hadRealmStage
                || hadBlindBoxHandles
                || _syncedActiveBindingHandles.Count > 0
                || _syncedSystemActiveBindingHandles.Count > 0
                || _syncedReplayBindingHandles.Count > 0
                || _syncedSystemReplayBindingHandles.Count > 0
                || _activeTrackedTemplateIds.Count > 0
                || _activeSystemTrackedTemplateIds.Count > 0;
            DisposeHandlesLocked(_syncedActiveBindingHandles);
            DisposeHandlesLocked(_syncedSystemActiveBindingHandles);
            DisposeHandlesLocked(_syncedReplayBindingHandles);
            DisposeHandlesLocked(_syncedSystemReplayBindingHandles);
            DisposeHandlesLocked(_syncedBlindBoxTooltipHandles);
            _lastBlindBoxTooltipSignature = string.Empty;
            _realmStageSnapshot = RealmStageSnapshot.Empty;
            _activeTrackedTemplateIds.Clear();
            _activeSystemTrackedTemplateIds.Clear();
            _multiEnchantments = new Dictionary<string, MultiEnchantmentEntry>(StringComparer.Ordinal);
            CurrentMaxEnchantmentSlots = 1;
            _lastMultiEnchantSignature = string.Empty;
            _lastEnchantSyncTickMs = 0;
            Interlocked.Exchange(ref _enchantResyncScheduled, 0);
            Interlocked.Exchange(ref _activeBindingsConsecutiveFailures, 0);
            Interlocked.Exchange(ref _activeBindingsRetryScheduled, 0);
            _lastVisualBindingsRev = string.Empty;
            _lastRequestedRev = string.Empty;
            _pendingObservedRev = string.Empty;
            _lastAppliedActiveSignature = string.Empty;
            _checkedVanillaRev = string.Empty;
            _checkedVanillaInstances.Clear();
            _pendingProbeInstanceIds.Clear();
            _inFlightProbeInstanceIds.Clear();
            ClearActiveBindingsEtagsLocked();
            RebuildTrackedTemplateIdsLocked();
        }
        if (hadAny)
        {
            NotifyVisualAndLocaleChanged("return-main-menu");
            if (hadMultiEnchant)
            {
                MainThreadDispatcher.Enqueue(() =>
                {
                    BazaarLauncher.Modules.VanillaRuntimeHotpathPatches.RefreshMultiEnchantmentViewsOnMainThread();
                });
            }
        }
        if (hadRealmStage)
        {
            RaiseRealmStageChangedSafe(RealmStageSnapshot.Empty);
        }
    }

    /// <summary>同步当前活跃对局或观战目标的自定义实例视觉与文案绑定（/api/mods/active-bindings）。</summary>
    internal void TriggerActiveBindingsSyncInBackground(string runId = null, string accountId = null, string watchCode = null)
    {
        if (BazaarLauncherPlugin.AcceptServerMods != null && !BazaarLauncherPlugin.AcceptServerMods.Value)
        {
            // 仅清理第三方服务器 Mod，保留并在下文继续拉取 sys_hextech:* 系统内置活跃绑定
            ClearThirdPartyServerModsKeepSystemActive();
        }

        if (Interlocked.CompareExchange(ref _activeBindingsInFlight, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _activeBindingsResyncQueued, 1);
            return;
        }

        CancellationToken syncCt = GetCurrentServerSyncToken();
        long capturedGen = Volatile.Read(ref _syncGeneration);

        _ = Task.Run(async () =>
        {
            try
            {
                await SyncActiveBindingsInternalAsync(runId, accountId, watchCode, capturedGen, syncCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[ModSync] 同步活跃对局绑定失败: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _activeBindingsInFlight, 0);
                if (Interlocked.Exchange(ref _activeBindingsResyncQueued, 0) != 0 && IsSyncGenerationCurrent(capturedGen))
                {
                    TriggerActiveBindingsSyncInBackground(runId, accountId, watchCode);
                }
            }
        });
    }

    internal static bool IsRfc4122UuidV5(string templateId)
    {
        if (string.IsNullOrWhiteSpace(templateId) || !Guid.TryParse(templateId.Trim(), out Guid id) || id == Guid.Empty)
            return false;
        byte[] b = id.ToByteArray();
        return ((b[7] >> 4) & 0x0F) == 5 && (b[8] & 0xC0) == 0x80;
    }

    /// <summary>当 3D 棋盘/商店新刷出的卡牌命中任意自定义独立模板（RFC 4122 UUIDv5 或已追踪模板）且尚未绑定时，按需触发防抖拉取 /api/mods/active-bindings。</summary>
    internal void NotifyUnboundInstanceSeen(string instanceId, string templateId)
    {
        if (string.IsNullOrEmpty(instanceId) || string.IsNullOrEmpty(templateId)) return;
        bool isStandaloneUuidV5 = IsRfc4122UuidV5(templateId);
        lock (_sync)
        {
            EnsureEtagScopeLocked();
            // 93 枚海克斯与全部自定义卡均使用独立 RFC 4122 UUIDv5，刷新出新卡时其 TemplateId 可能尚未进入 _trackedTemplateIds，
            // 必须放行 UUIDv5 与已追踪模板触发 active-bindings 同步，避免刷新后漏补动态数值/实例级贴图。
            if (!isStandaloneUuidV5 && !_trackedTemplateIds.Contains(templateId)) return;

            // P2-02：同一 revision 下已经服务端确认的“原版壳卡”实例直接 O(1) 早退，避免每 250ms 反复轮询 active-bindings
            if (!string.IsNullOrEmpty(_checkedVanillaRev)
                && string.Equals(_checkedVanillaRev, _lastVisualBindingsRev, StringComparison.Ordinal)
                && _checkedVanillaInstances.Contains(instanceId))
            {
                return;
            }

            // 同一实例若已在等待/在途探测队列中，无需重复入队触发多余轮询
            if (_inFlightProbeInstanceIds.Contains(instanceId) || _pendingProbeInstanceIds.Contains(instanceId))
            {
                return;
            }

            if (_pendingProbeInstanceIds.Count >= 512)
            {
                _pendingProbeInstanceIds.Clear();
            }
            _pendingProbeInstanceIds.Add(instanceId);
        }

        long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        long prevMs = Interlocked.Read(ref _lastAutoBindingsTickMs);
        if (nowMs - prevMs < 250)
        {
            if (Volatile.Read(ref _activeBindingsInFlight) != 0)
            {
                Interlocked.Exchange(ref _activeBindingsResyncQueued, 1);
                return;
            }
            // 上一次请求已结束但仍在防抖窗口内：延迟 260ms 补拉一次，避免快速连刷商店/战中生卡时漏同步
            if (Interlocked.CompareExchange(ref _activeBindingsResyncQueued, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(260, HttpClientHub.ShutdownToken).ConfigureAwait(false);
                        if (Interlocked.Exchange(ref _activeBindingsResyncQueued, 0) != 0)
                        {
                            Interlocked.Exchange(ref _lastAutoBindingsTickMs, DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond);
                            TriggerActiveBindingsSyncInBackground();
                        }
                    }
                    catch { }
                });
            }
            return;
        }
        Interlocked.Exchange(ref _lastAutoBindingsTickMs, nowMs);
        TriggerActiveBindingsSyncInBackground();
    }

    /// <summary>执行一次完整的 Mod 清单、PNG 资产、四层中文词典和活跃绑定同步。</summary>
    internal Task<bool> SyncAllAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        long gen = Volatile.Read(ref _syncGeneration);
        return SyncAllInternalAsync(forceRefresh, gen, ct);
    }

    private async Task<bool> SyncAllInternalAsync(bool forceRefresh, long capturedGen, CancellationToken ct)
    {
        string baseUrl = NameAuth.GetServerBaseUrl();
        if (string.IsNullOrWhiteSpace(baseUrl) || ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen))
        {
            return false;
        }

        int downloadedPngs = 0;
        int bindingCount = 0;
        int enabledMods = 0;

        // 0. 异步轻量探测 /healthz 的 X-GameData-ETag / gameDataEtag（零阻塞、404 静默跳过）
        _ = ProbeHealthzGameDataEtagAsync(ct);

        // 1. 拉取外挂四层中文词典 /api/localization/overlay（回退 /api/localization/zh-overlay）
        await SyncLocalizationOverlayAsync(forceRefresh, capturedGen, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return false;

        // 若用户关闭「允许接收服务器下发的 Mod」，卸载第三方服务器 Mod 贴图与文案，但仍放行系统内置海克斯活跃绑定（sys_hextech:*）
        if (BazaarLauncherPlugin.AcceptServerMods != null && !BazaarLauncherPlugin.AcceptServerMods.Value)
        {
            ClearThirdPartyServerModsKeepSystemActive();
            await SyncActiveBindingsInternalAsync(null, null, null, capturedGen, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return false;
            _lastSyncSummary = "已关闭接收第三方服务器 Mod（仅同步中文词典与系统海克斯视觉绑定）";
            _lastSyncUtc = DateTime.UtcNow;
            return true;
        }

        // 2. 拉取服务端 Mod 清单 /api/mods/manifest（P2-02：携带 If-None-Match 命中 304 直接早退复用内存缓存）
        const string manifestPath = "/api/mods/manifest";
        bool hasCachedManifest;
        lock (_sync)
        {
            EnsureEtagScopeLocked();
            // 若曾因关闭 AcceptServerMods 触发 ClearSyncedServerMods() 清空内存句柄，则跳过旧 ETag 强制全量重建
            hasCachedManifest = !string.IsNullOrEmpty(_lastModSetHash)
                && _serverMods.Count == _lastManifestTotalModCount
                && _customContents.Count == _lastManifestCustomContentCount
                && (_lastManifestVisualBindingCount == 0 || _syncedVisualHandles.Count > 0 || _syncedCardTextHandles.Count > 0);
        }
        string manifestIfNoneMatch = (!forceRefresh && hasCachedManifest) ? TryGetCachedEtag(manifestPath) : null;
        var manifestResp = await SendJsonObserveGameDataEtagAsync(HttpMethod.Get, manifestPath, null, ct, manifestIfNoneMatch).ConfigureAwait(false);
        if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return false;

        if (manifestResp.NotModified)
        {
            if (!string.IsNullOrWhiteSpace(manifestResp.ETag))
            {
                StoreCachedEtag(manifestPath, manifestResp.ETag);
            }
            lock (_sync)
            {
                enabledMods = _lastManifestEnabledMods;
                bindingCount = _lastManifestVisualBindingCount;
                downloadedPngs = _lastManifestDownloadedPngs;
            }
        }
        else if (manifestResp.Ok && !string.IsNullOrWhiteSpace(manifestResp.Body))
        {
            var root = JObject.Parse(manifestResp.Body);
            ObserveGameDataEtagFromJson(root, manifestPath);
            string modSetHash = (string)(root["modSetHash"] ?? root["manifestHash"]) ?? string.Empty;

            var parsedMods = new List<ServerModEntry>();
            if (root["mods"] is JArray modsArr)
            {
                foreach (var token in modsArr)
                {
                    if (token is not JObject mo) continue;
                    int cardCount = (int?)(mo["cardCount"] ?? mo["customCardCount"]) ?? 0;
                    int eventCount = (int?)(mo["eventCount"] ?? mo["customEventCount"]) ?? 0;
                    int assetCount = (int?)mo["assetCount"] ?? 0;
                    int heroPortraitCount = (int?)(mo["heroPortraitCount"] ?? mo["portraitCount"]) ?? 0;
                    int cardPatchCount = (int?)(mo["cardPatchCount"] ?? mo["patchCount"]) ?? 0;
                    string scopeStr = (string)mo["scope"] ?? "multiplayer-safe";
                    bool isVisualOnly = (bool?)mo["isVisualOnly"]
                        ?? (string.Equals(scopeStr, "visual-only", StringComparison.OrdinalIgnoreCase)
                            || (cardCount == 0 && eventCount == 0 && (heroPortraitCount > 0 || cardPatchCount > 0)));
                    var entry = new ServerModEntry
                    {
                        Id = (string)(mo["id"] ?? mo["modId"]) ?? string.Empty,
                        Name = (string)(mo["name"] ?? mo["nameZh"] ?? mo["id"]) ?? string.Empty,
                        Version = (string)mo["version"] ?? "1.0.0",
                        Author = (string)mo["author"] ?? string.Empty,
                        Description = (string)(mo["description"] ?? mo["descZh"]) ?? string.Empty,
                        Scope = scopeStr,
                        Enabled = (bool?)mo["enabled"] ?? true,
                        CustomCardCount = cardCount,
                        CustomEventCount = eventCount,
                        AssetCount = assetCount,
                        IsVisualOnly = isVisualOnly,
                        HeroPortraitCount = heroPortraitCount,
                        CardPatchCount = cardPatchCount,
                    };
                    if (!string.IsNullOrWhiteSpace(entry.Id))
                    {
                        parsedMods.Add(entry);
                        if (entry.Enabled) enabledMods++;
                    }
                }
            }

            // 按 SHA-256 增量下载自定义 PNG/JPEG 资产到统一共享 CAS 池
            var shaToLocalPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root["assets"] is JArray assetsArr)
            {
                foreach (var token in assetsArr)
                {
                    if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return false;
                    if (token is not JObject ao) continue;
                    string sha = NormalizeSha((string)(ao["sha256"] ?? ao["hash"]));
                    if (string.IsNullOrEmpty(sha)) continue;

                    string localPath = await EnsureAssetCachedAsync(sha, forceRefresh, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(localPath))
                    {
                        shaToLocalPath[sha] = localPath;
                        downloadedPngs++;
                    }
                }
            }

            // 解析并注册视觉与文案绑定
            var parsedContents = new List<ServerCustomContentItem>();
            var newVisualBindings = new List<CardVisualBinding>();
            var newTextOverrides = new List<CardTextOverride>();

            JToken bindingsToken = root["visualBindings"] ?? root["customCards"] ?? root["bindings"];
            if (bindingsToken is JArray bindingsArr)
            {
                foreach (var token in bindingsArr)
                {
                    if (token is not JObject bo) continue;
                    await ExtractBindingObjectAsync(bo, null, isActiveBinding: false, shaToLocalPath, parsedContents, newVisualBindings, newTextOverrides, forceRefresh, ct).ConfigureAwait(false);
                }
            }
            else if (bindingsToken is JObject bindingsMap)
            {
                foreach (var prop in bindingsMap.Properties())
                {
                    if (prop.Value is not JObject bo) continue;
                    await ExtractBindingObjectAsync(bo, prop.Name, isActiveBinding: false, shaToLocalPath, parsedContents, newVisualBindings, newTextOverrides, forceRefresh, ct).ConfigureAwait(false);
                }
            }

            // D3-P2-06：服务端已在 customCards 中按 cardType 统一承载 Item/Skill，移除废弃的 customSkills 死分支
            AppendCatalogSummary(root["customEvents"] as JArray, "EventEncounter", parsedContents);

            if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return false;

            ApplySyncedVisualAndTextHandles(newVisualBindings, newTextOverrides, isActiveBinding: false, capturedGen);
            bindingCount = newVisualBindings.Count;

            if (!string.IsNullOrWhiteSpace(manifestResp.ETag))
            {
                StoreCachedEtag(manifestPath, manifestResp.ETag);
            }

            lock (_sync)
            {
                if (!IsSyncGenerationCurrent(capturedGen)) return false;
                _serverMods = parsedMods;
                _customContents = parsedContents;
                var tracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in parsedContents)
                {
                    string tplId = !string.IsNullOrWhiteSpace(item.StandaloneTemplateId)
                        ? item.StandaloneTemplateId.Trim()
                        : item.BaseVisualTemplateId?.Trim();
                    if (!string.IsNullOrWhiteSpace(tplId))
                        tracked.Add(tplId);
                }
                _globalTrackedTemplateIds = tracked;
                RebuildTrackedTemplateIdsLocked();
                _lastModSetHash = modSetHash;
                _lastManifestEnabledMods = enabledMods;
                _lastManifestTotalModCount = parsedMods.Count;
                _lastManifestCustomContentCount = parsedContents.Count;
                _lastManifestVisualBindingCount = bindingCount;
                _lastManifestDownloadedPngs = downloadedPngs;
            }
        }

        // 3. 拉取当前活跃对局实例绑定
        await SyncActiveBindingsInternalAsync(null, null, null, capturedGen, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return false;

        _lastSyncUtc = DateTime.UtcNow;
        _lastSyncSummary = $"已同步 {enabledMods} 个 Mod / {bindingCount} 条视觉绑定 / 缓存 {downloadedPngs} 张贴图";

        BazaarLauncherPlugin.Host?.EventBus.Publish(new ModAssetsSyncedModEvent(
            enabledMods,
            bindingCount,
            downloadedPngs,
            _lastModSetHash));

        return true;
    }

    /// <summary>同步当前对局或观战目标的实例级绑定（P0-26 支援 ?watchCode=&amp;runId=&amp;accountId=；D3-P1-13 尊重 AcceptServerMods）。</summary>
    internal Task SyncActiveBindingsAsync(
        string runId = null,
        CancellationToken ct = default,
        string accountId = null,
        string watchCode = null)
    {
        long gen = Volatile.Read(ref _syncGeneration);
        return SyncActiveBindingsInternalAsync(runId, accountId, watchCode, gen, ct);
    }

    private void ResetActiveBindingsRetryState()
    {
        Interlocked.Exchange(ref _activeBindingsConsecutiveFailures, 0);
        Interlocked.Exchange(ref _activeBindingsRetryScheduled, 0);
    }

    /// <summary>
    /// Bug-08 侧信道加固：/api/mods/active-bindings 瞬时失败时保留已有副附魔/视觉缓存不清空，
    /// 复原去重 rev 并以指数退避（500→1000→2000→4000→8000ms，上限 5 次）自动后台补拉，彻底避免副附魔突然隐身。
    /// </summary>
    private void HandleActiveBindingsTransientFailure(
        string runId,
        string accountId,
        string watchCode,
        long capturedGen,
        int statusCode,
        string reason,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return;

        lock (_sync)
        {
            if (!IsSyncGenerationCurrent(capturedGen)) return;
            // 复原 _lastRequestedRev 为最后一次真正落地的权威 rev，避免同 rev 下一次观测被误去重跳过
            _lastRequestedRev = _lastVisualBindingsRev;
            ClearActiveBindingsEtagsLocked();
        }

        if (!ShouldRetryActiveBindingsFailure(statusCode, ct.IsCancellationRequested))
        {
            return;
        }

        int attempt = Interlocked.Increment(ref _activeBindingsConsecutiveFailures);
        if (attempt > MaxActiveBindingsRetryAttempts)
        {
            return;
        }

        int delayMs = ComputeActiveBindingsRetryDelayMs(attempt, ActiveBindingsRetryBaseDelayMs, ActiveBindingsRetryMaxDelayMs);
        if (Interlocked.CompareExchange(ref _activeBindingsRetryScheduled, 1, 0) != 0)
        {
            return;
        }

        BazaarLauncherPlugin.Log?.LogWarning(
            $"[ModSync] 活跃绑定/多附魔侧信道同步失败（{reason}），保留已有缓存并于 {delayMs}ms 后自动重试（第 {attempt}/{MaxActiveBindingsRetryAttempts} 次）");

        CancellationToken syncCt = GetCurrentServerSyncToken();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, syncCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref _activeBindingsRetryScheduled, 0);
                return;
            }
            Interlocked.Exchange(ref _activeBindingsRetryScheduled, 0);
            if (!IsSyncGenerationCurrent(capturedGen)) return;
            TriggerActiveBindingsSyncInBackground(runId, accountId, watchCode);
        });
    }

    private async Task SyncActiveBindingsInternalAsync(
        string runId,
        string accountId,
        string watchCode,
        long capturedGen,
        CancellationToken ct)
    {
        // D3-P1-13 + 需求3豁免：当 AcceptServerMods = false 时屏蔽所有第三方 Mod，但仍放行 sys_hextech:* 等系统内置玩法绑定
        bool systemOnly = BazaarLauncherPlugin.AcceptServerMods != null && !BazaarLauncherPlugin.AcceptServerMods.Value;
        if (systemOnly)
        {
            ClearThirdPartyServerModsKeepSystemActive();
        }

        if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return;

        var qp = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(watchCode)) qp.Add("watchCode=" + Uri.EscapeDataString(watchCode.Trim()));
        if (!string.IsNullOrWhiteSpace(runId)) qp.Add("runId=" + Uri.EscapeDataString(runId.Trim()));
        if (!string.IsNullOrWhiteSpace(accountId)) qp.Add("accountId=" + Uri.EscapeDataString(accountId.Trim()));
        string path = qp.Count > 0 ? "/api/mods/active-bindings?" + string.Join("&", qp) : "/api/mods/active-bindings";

        bool isDefaultLocalQuery = qp.Count == 0;
        List<string> probedSnapshot = null;
        string revBeforeRequest;
        bool hasActiveCacheState;
        lock (_sync)
        {
            EnsureEtagScopeLocked();
            revBeforeRequest = _lastVisualBindingsRev;
            bool filterModeChanged = _lastActiveBindingsSystemOnly != systemOnly;
            if (filterModeChanged)
            {
                _lastActiveBindingsSystemOnly = systemOnly;
                _lastAppliedActiveSignature = string.Empty;
            }
            // 若 _lastVisualBindingsRev 为空或 AcceptServerMods 过滤模式切换，清空旧活跃绑定 ETag 强制拉 200 重新过滤
            hasActiveCacheState = !filterModeChanged && !string.IsNullOrEmpty(revBeforeRequest);
            if (!hasActiveCacheState)
            {
                ClearActiveBindingsEtagsLocked();
            }

            if (isDefaultLocalQuery && _pendingProbeInstanceIds.Count > 0)
            {
                probedSnapshot = new List<string>(_pendingProbeInstanceIds);
                _pendingProbeInstanceIds.Clear();
                for (int i = 0; i < probedSnapshot.Count; i++)
                {
                    _inFlightProbeInstanceIds.Add(probedSnapshot[i]);
                }
            }
        }

        try
        {
            string primaryIfNoneMatch = hasActiveCacheState ? TryGetCachedEtag(path) : null;
            var resp = await SendJsonObserveGameDataEtagAsync(HttpMethod.Get, path, null, ct, primaryIfNoneMatch).ConfigureAwait(false);
            string usedPath = path;

            if (resp.NotModified)
            {
                ResetActiveBindingsRetryState();
                if (!string.IsNullOrWhiteSpace(resp.ETag))
                {
                    StoreCachedEtag(usedPath, resp.ETag);
                }
                if (isDefaultLocalQuery)
                {
                    ConfirmProbedVanillaInstances(probedSnapshot, null, revBeforeRequest, capturedGen);
                }
                // P2-02：HTTP 304 Not Modified 直接复用内存绑定缓存，零反序列化、零句柄重建、零主线程重绘
                return;
            }

            if (!resp.Ok && !string.IsNullOrWhiteSpace(runId))
            {
                string fallbackPath = $"/api/runs/{Uri.EscapeDataString(runId)}/visual-bindings";
                string fallbackIfNoneMatch = hasActiveCacheState ? TryGetCachedEtag(fallbackPath) : null;
                resp = await SendJsonObserveGameDataEtagAsync(HttpMethod.Get, fallbackPath, null, ct, fallbackIfNoneMatch).ConfigureAwait(false);
                usedPath = fallbackPath;
                if (resp.NotModified)
                {
                    ResetActiveBindingsRetryState();
                    if (!string.IsNullOrWhiteSpace(resp.ETag))
                    {
                        StoreCachedEtag(usedPath, resp.ETag);
                    }
                    return;
                }
            }

            if (!resp.Ok || string.IsNullOrWhiteSpace(resp.Body))
            {
                if (resp.StatusCode == 401 || resp.StatusCode == 403 || resp.StatusCode == 204 || (resp.Ok && string.IsNullOrWhiteSpace(resp.Body)))
                {
                    ClearRealmStageSnapshot(resp.Ok ? "empty-response" : $"http-{resp.StatusCode}");
                }
                string failReason = !string.IsNullOrWhiteSpace(resp.Error)
                    ? resp.Error
                    : (resp.Ok ? "空响应体" : $"HTTP {resp.StatusCode}");
                HandleActiveBindingsTransientFailure(runId, accountId, watchCode, capturedGen, resp.StatusCode, failReason, ct);
                return;
            }
            if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return;

            JObject root;
            try
            {
                root = JObject.Parse(resp.Body);
            }
            catch (Exception parseEx)
            {
                HandleActiveBindingsTransientFailure(runId, accountId, watchCode, capturedGen, 0, "JSON解析失败: " + parseEx.Message, ct);
                return;
            }
            ResetActiveBindingsRetryState();
            ObserveGameDataEtagFromJson(root, usedPath);
            string rev = ((string)(root["revision"] ?? root["visualBindingsRev"]))?.Trim();
            if (!string.IsNullOrWhiteSpace(rev))
            {
                lock (_sync)
                {
                    if (IsSyncGenerationCurrent(capturedGen))
                    {
                        _lastVisualBindingsRev = rev;
                        _lastRequestedRev = rev;
                        if (string.Equals(_pendingObservedRev, rev, StringComparison.Ordinal))
                        {
                            _pendingObservedRev = string.Empty;
                        }
                    }
                }
            }

            var shaToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var visuals = new List<CardVisualBinding>();
            var texts = new List<CardTextOverride>();
            var activeContents = new List<ServerCustomContentItem>();
            var activeTracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 多附魔侧信道同步（纯原版 0 Mod 局亦同样生效）
            string currentMultiEnchantSig = UpdateMultiEnchantmentSideband(root);

            // 领域舞台表现层侧信道同步（100% 向后兼容旧服务端；0 新增 Harmony 挂点完成盲盒 Tooltip 遮蔽）
            UpdateRealmStageSideband(root, capturedGen);

            // 同步解析 templateCatalog：建立两级查找字典并补充模板级绑定
            var templateCatalogByKey = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            JToken catalogToken = root["templateCatalog"] ?? root["templates"];
            if (catalogToken is JObject catObj)
            {
                foreach (var prop in catObj.Properties())
                {
                    if (prop.Value is not JObject bo) continue;
                    IndexCatalogBinding(templateCatalogByKey, bo, prop.Name);
                    if (systemOnly && !IsSystemBuiltinBindingObject(bo, prop.Name)) continue;
                    await ExtractBindingObjectAsync(bo, prop.Name, isActiveBinding: false, shaToPath, activeContents, visuals, texts, false, ct).ConfigureAwait(false);
                }
            }
            else if (catalogToken is JArray catArr)
            {
                foreach (var token in catArr)
                {
                    if (token is not JObject bo) continue;
                    IndexCatalogBinding(templateCatalogByKey, bo, null);
                    if (systemOnly && !IsSystemBuiltinBindingObject(bo, null)) continue;
                    await ExtractBindingObjectAsync(bo, null, isActiveBinding: false, shaToPath, activeContents, visuals, texts, false, ct).ConfigureAwait(false);
                }
            }

            JToken mapToken = root["bindings"] ?? root["activeBindings"] ?? root;
            if (mapToken is JObject mapObj)
            {
                foreach (var prop in mapObj.Properties())
                {
                    if (prop.Value is not JObject bo) continue;
                    JObject resolvedBo = ResolveBindingWithCatalog(bo, templateCatalogByKey);
                    if (systemOnly && !IsSystemBuiltinBindingObject(resolvedBo, prop.Name)) continue;
                    await ExtractBindingObjectAsync(resolvedBo, prop.Name, isActiveBinding: true, shaToPath, activeContents, visuals, texts, false, ct).ConfigureAwait(false);
                }
            }
            else if (mapToken is JArray arr)
            {
                foreach (var token in arr)
                {
                    if (token is not JObject bo) continue;
                    JObject resolvedBo = ResolveBindingWithCatalog(bo, templateCatalogByKey);
                    if (systemOnly && !IsSystemBuiltinBindingObject(resolvedBo, null)) continue;
                    await ExtractBindingObjectAsync(resolvedBo, null, isActiveBinding: true, shaToPath, activeContents, visuals, texts, false, ct).ConfigureAwait(false);
                }
            }

            if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return;

            var activeSystemTracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in activeContents)
            {
                string tplId = !string.IsNullOrWhiteSpace(item.StandaloneTemplateId)
                    ? item.StandaloneTemplateId.Trim()
                    : item.BaseVisualTemplateId?.Trim();
                if (!string.IsNullOrWhiteSpace(tplId))
                {
                    if (IsSystemBuiltinModId(item.ModId) || IsSystemHistoricalModId(item.ModId)
                        || IsSystemBuiltinBindingKey(item.CustomId) || IsSystemHistoricalBindingKey(item.CustomId))
                        activeSystemTracked.Add(tplId);
                    else
                        activeTracked.Add(tplId);
                }
            }

            lock (_sync)
            {
                if (!IsSyncGenerationCurrent(capturedGen)) return;
                _activeTrackedTemplateIds = activeTracked;
                _activeSystemTrackedTemplateIds = activeSystemTracked;
                RebuildTrackedTemplateIdsLocked();
            }

            ApplySyncedVisualAndTextHandles(visuals, texts, isActiveBinding: true, capturedGen, currentMultiEnchantSig);

            if (!string.IsNullOrWhiteSpace(resp.ETag))
            {
                StoreCachedEtag(usedPath, resp.ETag);
            }

            if (isDefaultLocalQuery)
            {
                var boundIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < visuals.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(visuals[i].InstanceId))
                    {
                        boundIds.Add(visuals[i].InstanceId);
                    }
                }
                for (int i = 0; i < texts.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(texts[i].InstanceId))
                    {
                        boundIds.Add(texts[i].InstanceId);
                    }
                }
                ConfirmProbedVanillaInstances(probedSnapshot, boundIds, rev, capturedGen);
            }
        }
        finally
        {
            if (probedSnapshot != null && probedSnapshot.Count > 0)
            {
                lock (_sync)
                {
                    for (int i = 0; i < probedSnapshot.Count; i++)
                    {
                        _inFlightProbeInstanceIds.Remove(probedSnapshot[i]);
                    }
                }
            }
        }
    }

    /// <summary>P0-26：消费战报回放记录内嵌的 visualBindings / visualBindingsJson 快照，以独立句柄组还原历史卡图与双语文案。</summary>
    internal async Task ApplyReplayVisualBindingsSnapshotAsync(JToken visualBindingsToken, CancellationToken ct = default)
    {
        if (visualBindingsToken == null || visualBindingsToken.Type == JTokenType.Null)
        {
            ClearReplayVisualBindings();
            return;
        }
        bool systemOnly = BazaarLauncherPlugin.AcceptServerMods != null && !BazaarLauncherPlugin.AcceptServerMods.Value;

        JToken parsed = visualBindingsToken;
        if (visualBindingsToken.Type == JTokenType.String)
        {
            string raw = visualBindingsToken.Value<string>();
            if (string.IsNullOrWhiteSpace(raw))
            {
                ClearReplayVisualBindings();
                return;
            }
            try { parsed = JToken.Parse(raw); }
            catch { return; }
        }

        var shaToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var visuals = new List<CardVisualBinding>();
        var texts = new List<CardTextOverride>();
        var dummy = new List<ServerCustomContentItem>();

        JToken inner = parsed is JObject jo && (jo["bindings"] != null || jo["visualBindings"] != null)
            ? (jo["bindings"] ?? jo["visualBindings"])
            : parsed;

        if (inner is JObject mapObj)
        {
            foreach (var prop in mapObj.Properties())
            {
                if (prop.Value is not JObject bo) continue;
                if (systemOnly && !IsSystemBuiltinBindingObject(bo, prop.Name)) continue;
                await ExtractBindingObjectAsync(bo, prop.Name, isActiveBinding: true, shaToPath, dummy, visuals, texts, false, ct).ConfigureAwait(false);
            }
        }
        else if (inner is JArray arr)
        {
            foreach (var token in arr)
            {
                if (token is not JObject bo) continue;
                if (systemOnly && !IsSystemBuiltinBindingObject(bo, null)) continue;
                await ExtractBindingObjectAsync(bo, null, isActiveBinding: true, shaToPath, dummy, visuals, texts, false, ct).ConfigureAwait(false);
            }
        }

        var visualReg = BazaarLauncherPlugin.Host?.VisualRegistry;
        var l10nReg = BazaarLauncherPlugin.Host?.LocalizationRegistry;
        lock (_sync)
        {
            DisposeHandlesLocked(_syncedReplayBindingHandles);
            DisposeHandlesLocked(_syncedSystemReplayBindingHandles);
            if (visualReg != null)
            {
                foreach (var v in visuals)
                {
                    v.Priority = Math.Max(v.Priority, 600);
                    var targetList = IsSystemBuiltinVisual(v) ? _syncedSystemReplayBindingHandles : _syncedReplayBindingHandles;
                    targetList.Add(visualReg.RegisterVisualBinding(v));
                }
            }
            if (l10nReg != null)
            {
                foreach (var t in texts)
                {
                    t.Priority = Math.Max(t.Priority, 600);
                    var targetList = IsSystemBuiltinText(t) ? _syncedSystemReplayBindingHandles : _syncedReplayBindingHandles;
                    targetList.Add(l10nReg.RegisterCardTextOverride(t));
                }
            }
        }
        NotifyVisualAndLocaleChanged("replay-bindings");
    }

    internal void ClearReplayVisualBindings()
    {
        bool hadAny;
        lock (_sync)
        {
            hadAny = _syncedReplayBindingHandles.Count > 0 || _syncedSystemReplayBindingHandles.Count > 0;
            DisposeHandlesLocked(_syncedReplayBindingHandles);
            DisposeHandlesLocked(_syncedSystemReplayBindingHandles);
        }
        if (hadAny)
        {
            NotifyVisualAndLocaleChanged("clear-replay-bindings");
        }
    }

    private async Task SyncLocalizationOverlayAsync(bool forceRefresh, long capturedGen, CancellationToken ct)
    {
        const string primaryPath = "/api/localization/overlay";
        const string fallbackPath = "/api/localization/zh-overlay?locale=zh-CN";

        // P2-02：非强制刷新且本地已同步过词典时携带 If-None-Match；收到 304 直接早退零写盘零重载
        bool canUseEtag = !forceRefresh && !string.IsNullOrEmpty(_lastOverlaySha256);
        string primaryIfNoneMatch = canUseEtag ? TryGetCachedEtag(primaryPath) : null;
        var resp = await NameAuth.GetJsonAsync(primaryPath, ct, primaryIfNoneMatch).ConfigureAwait(false);
        string usedPath = primaryPath;

        if (resp.NotModified)
        {
            if (!string.IsNullOrWhiteSpace(resp.ETag))
            {
                StoreCachedEtag(usedPath, resp.ETag);
            }
            return;
        }

        if (!resp.Ok)
        {
            string fallbackIfNoneMatch = canUseEtag ? TryGetCachedEtag(fallbackPath) : null;
            resp = await NameAuth.GetJsonAsync(fallbackPath, ct, fallbackIfNoneMatch).ConfigureAwait(false);
            usedPath = fallbackPath;
            if (resp.NotModified)
            {
                if (!string.IsNullOrWhiteSpace(resp.ETag))
                {
                    StoreCachedEtag(usedPath, resp.ETag);
                }
                return;
            }
        }

        if (ct.IsCancellationRequested || !IsSyncGenerationCurrent(capturedGen)) return;

        if (resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
        {
            if (!string.IsNullOrWhiteSpace(resp.ETag))
            {
                StoreCachedEtag(usedPath, resp.ETag);
            }
            try
            {
                string sha = ComputeSha256Hex(Encoding.UTF8.GetBytes(resp.Body));
                if (forceRefresh || !string.Equals(sha, _lastOverlaySha256, StringComparison.OrdinalIgnoreCase))
                {
                    _lastOverlaySha256 = sha;
                    AtomicWriteText(OverlayCachePath, resp.Body);
                    Modules.LocalizationOverlayModule.Instance?.LoadOverlayJson(resp.Body, "server-sync");
                }
            }
            catch (Exception ex)
            {
                BazaarLauncherPlugin.Log?.LogWarning("[ModSync] 解析外挂汉化词典失败: " + ex.Message);
            }
        }
        else if (File.Exists(OverlayCachePath))
        {
            try
            {
                string cached = File.ReadAllText(OverlayCachePath, Encoding.UTF8);
                Modules.LocalizationOverlayModule.Instance?.LoadOverlayJson(cached, "disk-cache");
            }
            catch { }
        }
    }

    private async Task ExtractBindingObjectAsync(
        JObject bo,
        string keyHint,
        bool isActiveBinding,
        Dictionary<string, string> shaCache,
        List<ServerCustomContentItem> contents,
        List<CardVisualBinding> visuals,
        List<CardTextOverride> texts,
        bool forceRefresh,
        CancellationToken ct)
    {
        string instanceId = (string)(bo["instanceId"] ?? bo["InstanceId"]);
        // 仅在解析 /api/mods/active-bindings 实例级映射表时允许用字典键作为 instanceId，避免把含下划线的 customId 误判为 instanceId
        if (isActiveBinding && string.IsNullOrWhiteSpace(instanceId) && !string.IsNullOrWhiteSpace(keyHint))
        {
            instanceId = keyHint;
        }

        string customId = (string)(bo["customId"] ?? bo["customCardId"] ?? bo["id"]) ?? (!isActiveBinding ? keyHint : null) ?? string.Empty;
        string modId = (string)(bo["modId"] ?? bo["ModId"]) ?? "server-mod";
        // 零借壳架构：优先读取 standaloneTemplateId，兼容回退 baseVisualTemplateId / templateId
        string explicitStandaloneId = ((string)(bo["standaloneTemplateId"] ?? bo["StandaloneTemplateId"]))?.Trim() ?? string.Empty;
        string fallbackTemplateId = ((string)(bo["baseVisualTemplateId"] ?? bo["templateId"] ?? bo["TemplateId"]))?.Trim() ?? string.Empty;
        string resolvedTemplateId = !string.IsNullOrEmpty(explicitStandaloneId) ? explicitStandaloneId : fallbackTemplateId;
        string cardType = (string)(bo["cardType"] ?? bo["type"]) ?? "Item";
        string size = (string)(bo["size"] ?? bo["Size"]) ?? "Medium";
        string nameZh = (string)(bo["nameZh"] ?? bo["titleZh"] ?? bo["title"]) ?? string.Empty;
        string titleEn = (string)(bo["titleEn"] ?? bo["nameEn"]) ?? string.Empty;
        string descZh = (string)(bo["descZh"] ?? bo["descriptionZh"] ?? bo["description"]) ?? string.Empty;
        string descEn = (string)(bo["descEn"] ?? bo["descriptionEn"]) ?? string.Empty;
        // 对齐服务端 CustomCardVisualBinding.CustomArtSha256 与 CustomBgArtSha256（D3-P1-11）
        string artSha = NormalizeSha((string)(bo["customArtSha256"] ?? bo["customArtHash"] ?? bo["artSha256"] ?? bo["sha256"]));
        string bgArtSha = NormalizeSha((string)(bo["customBgArtSha256"] ?? bo["bgArtSha256"]));

        string localArtPath = string.Empty;
        if (!string.IsNullOrEmpty(artSha))
        {
            if (!shaCache.TryGetValue(artSha, out localArtPath))
            {
                localArtPath = await EnsureAssetCachedAsync(artSha, forceRefresh, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(localArtPath))
                {
                    shaCache[artSha] = localArtPath;
                }
            }
        }

        string localBgArtPath = string.Empty;
        if (!string.IsNullOrEmpty(bgArtSha))
        {
            if (!shaCache.TryGetValue(bgArtSha, out localBgArtPath))
            {
                localBgArtPath = await EnsureAssetCachedAsync(bgArtSha, forceRefresh, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(localBgArtPath))
                {
                    shaCache[bgArtSha] = localBgArtPath;
                }
            }
        }

        var contentItem = new ServerCustomContentItem
        {
            ModId = modId,
            CustomId = customId,
            StandaloneTemplateId = resolvedTemplateId,
            BaseVisualTemplateId = resolvedTemplateId,
            CardType = cardType,
            Size = size,
            NameZh = nameZh,
            DescZh = descZh,
            ArtSha256 = artSha,
            LocalArtPath = localArtPath,
        };
        contents.Add(contentItem);

        bool? explicitPatch = (bool?)bo["isPatchOverride"];
        bool isPatchOverride = explicitPatch
            ?? (!string.IsNullOrWhiteSpace(resolvedTemplateId)
                && string.Equals(customId, resolvedTemplateId, StringComparison.OrdinalIgnoreCase));
        bool isStandaloneUuidV5 = IsRfc4122UuidV5(resolvedTemplateId);
        bool instanceOnly = (bool?)(bo["instanceOnly"] ?? bo["InstanceOnly"]) ?? false;
        // 严格实例隔离：显式 instanceOnly 或来自 active-bindings 且携带 InstanceId 的动态实例覆写（如灵魂缝合/左右反转/动态步骤），
        // 绝不允许写入 TemplateId 桶，避免同模板其他未改造副本被串名/串词条/串翻转污染（模板级覆写已由 templateCatalog 独立提供）。
        bool isInstanceScopedBinding = instanceOnly || (isActiveBinding && !string.IsNullOrWhiteSpace(instanceId));

        // 零借壳直连模板桶：所有显式 standaloneTemplateId / RFC 4122 UUIDv5 独立自定义卡/技能/事件以及原位 Patch 均直接进入 TemplateId 桶；
        // 仅在极端兼容老服下发非 UUIDv5 原版底壳 GUID 且非原位 Patch，或当前条目为严格实例级绑定时禁止落入 TemplateId 桶。
        bool allowTemplateBucket = !isInstanceScopedBinding
            && !string.IsNullOrWhiteSpace(resolvedTemplateId)
            && (!string.IsNullOrEmpty(explicitStandaloneId)
                || isStandaloneUuidV5
                || isPatchOverride
                || string.IsNullOrWhiteSpace(customId));

        CardVisualTarget resolvedTarget = MapVisualTarget((string)bo["visualTarget"], cardType);
        CardMonsterPreviewInfo monsterPreview = ParseMonsterPreview(bo["monsterPreview"] as JObject);

        bool keepEncounterBaseTpl = !string.IsNullOrWhiteSpace(instanceId)
            && !string.IsNullOrWhiteSpace(resolvedTemplateId)
            && (resolvedTarget == CardVisualTarget.EncounterPortrait || resolvedTarget == CardVisualTarget.EncounterBackground);

        bool flipArtHorizontal = (bool?)bo["flipArtHorizontal"] ?? false;
        string rawSizeOverride = ((string)(bo["sizeOverride"] ?? bo["SizeOverride"]))?.Trim();
        if (string.IsNullOrEmpty(rawSizeOverride) && isPatchOverride)
        {
            string explicitSize = ((string)(bo["size"] ?? bo["Size"]))?.Trim();
            if (!string.IsNullOrEmpty(explicitSize)) rawSizeOverride = explicitSize;
        }
        string sizeOverride = NormalizeCardSizeToken(rawSizeOverride);

        if (!string.IsNullOrEmpty(localArtPath) || monsterPreview != null || flipArtHorizontal || !string.IsNullOrEmpty(sizeOverride))
        {
            visuals.Add(new CardVisualBinding
            {
                ModId = modId,
                InstanceId = instanceId,
                CustomCardId = customId,
                TemplateId = (allowTemplateBucket || keepEncounterBaseTpl) ? resolvedTemplateId : null,
                Target = resolvedTarget,
                LocalImagePath = localArtPath ?? string.Empty,
                ContentSha256 = artSha,
                BgArtPath = string.IsNullOrEmpty(localBgArtPath) ? null : localBgArtPath,
                BgArtSha256 = string.IsNullOrEmpty(bgArtSha) ? null : bgArtSha,
                IsPatchOverride = isPatchOverride,
                IsCustomBorrowShell = false,
                MonsterPreview = monsterPreview,
                DisableParallaxPremium = (bool?)bo["disableParallaxPremium"] ?? true,
                FlipArtHorizontal = flipArtHorizontal,
                HeroPortraitHero = (string)bo["heroPortraitHero"],
                HeroPortraitScale = (float?)bo["heroPortraitScale"] ?? 1.0f,
                HeroPortraitOffsetX = (float?)bo["heroPortraitOffsetX"] ?? 0.0f,
                HeroPortraitOffsetY = (float?)bo["heroPortraitOffsetY"] ?? 0.0f,
                HeroPortraitHideAnimatedSpine = (bool?)bo["heroPortraitHideAnimatedSpine"] ?? true,
                HeroPortraitTargetSkinId = (string)bo["heroPortraitTargetSkinId"],
                SizeOverride = sizeOverride,
                Priority = string.IsNullOrWhiteSpace(instanceId) ? 100 : 500,
            });
        }

        // D3-P1-11：独立奇遇/野怪背景图绑定
        if (!string.IsNullOrEmpty(localBgArtPath))
        {
            visuals.Add(new CardVisualBinding
            {
                ModId = modId,
                InstanceId = instanceId,
                CustomCardId = customId,
                TemplateId = (allowTemplateBucket || keepEncounterBaseTpl) ? resolvedTemplateId : null,
                Target = CardVisualTarget.EncounterBackground,
                LocalImagePath = localBgArtPath,
                ContentSha256 = bgArtSha,
                IsPatchOverride = isPatchOverride,
                IsCustomBorrowShell = false,
                DisableParallaxPremium = true,
                Priority = string.IsNullOrWhiteSpace(instanceId) ? 100 : 500,
            });
        }

        string[] activeTips = ReadStringArray(bo["activeTooltipsZh"] ?? bo["activeTooltips"]);
        string[] activeTipsEn = ReadStringArray(bo["activeTooltipsEn"]);
        string[] passiveTips = ReadStringArray(bo["passiveTooltipsZh"] ?? bo["passiveTooltips"]);
        string[] passiveTipsEn = ReadStringArray(bo["passiveTooltipsEn"]);
        string[] extraTags = ReadStringArray(bo["tags"] ?? bo["extraDisplayTags"] ?? bo["displayTags"]);
        Dictionary<string, string[]> enchantTips = ParseEnchantTooltipsMap(bo["enchantTooltipsZh"] as JObject);
        Dictionary<string, string[]> enchantTipsEn = ParseEnchantTooltipsMap(bo["enchantTooltipsEn"] as JObject);

        Dictionary<string, Dictionary<string, double>> tierAttrs = null;
        if (bo["tierAttributes"] is JObject taObj)
        {
            tierAttrs = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
            foreach (var tp in taObj.Properties())
            {
                if (tp.Value is not JObject attrMap) continue;
                var inner = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var ap in attrMap.Properties())
                {
                    if (ap.Value != null
                        && double.TryParse(ap.Value.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dv))
                        inner[ap.Name] = dv;
                }
                if (inner.Count > 0) tierAttrs[tp.Name] = inner;
            }
        }

        Dictionary<string, CardPreviewAttrOp[]> enchPreviewOps = null;
        if (bo["enchantmentPreviewOps"] is JObject epoObj)
        {
            enchPreviewOps = new Dictionary<string, CardPreviewAttrOp[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var ep in epoObj.Properties())
            {
                if (ep.Value is not JArray opArr) continue;
                var opList = new List<CardPreviewAttrOp>(opArr.Count);
                foreach (var item in opArr)
                {
                    if (item is not JObject opObj) continue;
                    string attrName = ((string)opObj["attribute"])?.Trim();
                    if (string.IsNullOrEmpty(attrName)) continue;
                    double opVal = 0;
                    if (opObj["value"] != null)
                    {
                        double.TryParse(opObj["value"].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out opVal);
                    }
                    double? srcMult = null;
                    if (opObj["sourceMultiplier"] != null &&
                        double.TryParse(opObj["sourceMultiplier"].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sm))
                    {
                        srcMult = sm;
                    }
                    double? srcOffset = null;
                    if (opObj["sourceAddOffset"] != null &&
                        double.TryParse(opObj["sourceAddOffset"].ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double so))
                    {
                        srcOffset = so;
                    }
                    opList.Add(new CardPreviewAttrOp
                    {
                        Attribute = attrName,
                        Operation = ((string)opObj["operation"])?.Trim() ?? "Set",
                        Value = opVal,
                        SourceAttribute = ((string)opObj["sourceAttribute"])?.Trim(),
                        SourceMultiplier = srcMult,
                        SourceAddOffset = srcOffset,
                    });
                }
                enchPreviewOps[ep.Name] = opList.ToArray();
            }
        }

        CardCounterDisplayInfo[] counterDisplays = null;
        if (bo["counterDisplays"] is JArray cdArr && cdArr.Count > 0)
        {
            var cdList = new List<CardCounterDisplayInfo>(cdArr.Count);
            foreach (var item in cdArr)
            {
                if (item is not JObject cdo) continue;
                string syncAttr = ((string)(cdo["syncAttribute"] ?? cdo["attr"]))?.Trim();
                if (string.IsNullOrEmpty(syncAttr)) continue;
                cdList.Add(new CardCounterDisplayInfo
                {
                    LabelZh = ((string)(cdo["labelZh"] ?? cdo["label"]))?.Trim() ?? string.Empty,
                    SyncAttribute = syncAttr,
                    MaxValue = (int?)cdo["maxValue"],
                    MaxAttr = ((string)cdo["maxAttr"])?.Trim(),
                    ColorHex = ((string)(cdo["colorHex"] ?? cdo["accentColor"]))?.Trim(),
                    HideWhenZero = (bool?)cdo["hideWhenZero"] ?? false,
                    Style = ((string)cdo["style"])?.Trim(),
                    ValueType = ((string)(cdo["valueType"] ?? cdo["valueFormat"]))?.Trim(),
                    Format = ((string)cdo["format"])?.Trim(),
                    Unit = ((string)cdo["unit"])?.Trim(),
                    Position = ((string)cdo["position"])?.Trim(),
                });
            }
            if (cdList.Count > 0) counterDisplays = cdList.ToArray();
        }

        bool replaceTags = (bool?)(bo["replaceTags"] ?? bo["ReplaceTags"]) ?? false;
        bool clearQuests = (bool?)(bo["clearQuests"] ?? bo["ClearQuests"]) ?? false;
        string versionBadge = ((string)(bo["versionBadge"] ?? bo["VersionBadge"]))?.Trim();
        if (string.IsNullOrEmpty(versionBadge)) versionBadge = null;

        if (!string.IsNullOrWhiteSpace(nameZh) || !string.IsNullOrWhiteSpace(titleEn)
            || !string.IsNullOrWhiteSpace(descZh) || !string.IsNullOrWhiteSpace(descEn)
            || (activeTips != null && activeTips.Length > 0)
            || (activeTipsEn != null && activeTipsEn.Length > 0)
            || (passiveTips != null && passiveTips.Length > 0)
            || (passiveTipsEn != null && passiveTipsEn.Length > 0)
            || (enchantTips != null && enchantTips.Count > 0)
            || (enchantTipsEn != null && enchantTipsEn.Count > 0)
            || (extraTags != null && extraTags.Length > 0)
            || replaceTags
            || clearQuests
            || !string.IsNullOrEmpty(versionBadge)
            || !string.IsNullOrEmpty(sizeOverride)
            || (tierAttrs != null && tierAttrs.Count > 0)
            || (enchPreviewOps != null && enchPreviewOps.Count > 0)
            || (counterDisplays != null && counterDisplays.Length > 0)
            || monsterPreview != null)
        {
            texts.Add(new CardTextOverride
            {
                ModId = modId,
                InstanceId = instanceId,
                CustomCardId = customId,
                TemplateId = allowTemplateBucket ? resolvedTemplateId : null,
                Locale = "zh-CN",
                Title = string.IsNullOrWhiteSpace(nameZh) ? null : nameZh,
                TitleEn = string.IsNullOrWhiteSpace(titleEn) ? null : titleEn,
                Description = string.IsNullOrWhiteSpace(descZh) ? null : descZh,
                DescriptionEn = string.IsNullOrWhiteSpace(descEn) ? null : descEn,
                ActiveTooltips = activeTips,
                ActiveTooltipsEn = activeTipsEn,
                PassiveTooltips = passiveTips,
                PassiveTooltipsEn = passiveTipsEn,
                EnchantmentTooltips = enchantTips,
                EnchantmentTooltipsEn = enchantTipsEn,
                ExtraDisplayTags = extraTags,
                ReplaceTags = replaceTags,
                ClearQuests = clearQuests,
                VersionBadge = versionBadge,
                SizeOverride = sizeOverride,
                TierAttributes = tierAttrs,
                EnchantmentPreviewOps = enchPreviewOps,
                CounterDisplays = counterDisplays,
                IsPatchOverride = isPatchOverride,
                IsCustomBorrowShell = false,
                MonsterPreview = monsterPreview,
                Priority = string.IsNullOrWhiteSpace(instanceId) ? 100 : 500,
            });
        }
    }

    private static string NormalizeCardSizeToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.Equals("Small", StringComparison.OrdinalIgnoreCase)) return "Small";
        if (s.Equals("Medium", StringComparison.OrdinalIgnoreCase)) return "Medium";
        if (s.Equals("Large", StringComparison.OrdinalIgnoreCase)) return "Large";
        return null;
    }

    private static void IndexCatalogBinding(Dictionary<string, JObject> map, JObject bo, string propKey)
    {
        if (map == null || bo == null) return;
        if (!string.IsNullOrWhiteSpace(propKey)) map[propKey.Trim()] = bo;
        string cid = ((string)(bo["customId"] ?? bo["customCardId"] ?? bo["id"]))?.Trim();
        if (!string.IsNullOrEmpty(cid)) map[cid] = bo;
        string stid = ((string)(bo["standaloneTemplateId"] ?? bo["StandaloneTemplateId"]))?.Trim();
        if (!string.IsNullOrEmpty(stid)) map[stid] = bo;
        string tid = ((string)(bo["templateId"] ?? bo["TemplateId"] ?? bo["baseVisualTemplateId"]))?.Trim();
        if (!string.IsNullOrEmpty(tid)) map[tid] = bo;
    }

    /// <summary>
    /// 两级查询合并：当 /api/mods/active-bindings 的实例级 bindings 条目仅携带轻量引用键时，
    /// 自动从同帧 templateCatalog 补齐静态文案、标签、尺寸、任务清除与附魔预览运算，同时实例自身字段优先覆盖。
    /// </summary>
    private static JObject ResolveBindingWithCatalog(JObject instanceBo, Dictionary<string, JObject> catalog)
    {
        if (instanceBo == null || catalog == null || catalog.Count == 0) return instanceBo;

        JObject baseTpl = null;
        string[] lookupKeys =
        {
            ((string)(instanceBo["templateRef"] ?? instanceBo["catalogKey"]))?.Trim(),
            ((string)(instanceBo["customId"] ?? instanceBo["customCardId"] ?? instanceBo["id"]))?.Trim(),
            ((string)(instanceBo["standaloneTemplateId"] ?? instanceBo["StandaloneTemplateId"]))?.Trim(),
            ((string)(instanceBo["templateId"] ?? instanceBo["TemplateId"] ?? instanceBo["baseVisualTemplateId"]))?.Trim(),
        };

        for (int i = 0; i < lookupKeys.Length; i++)
        {
            string k = lookupKeys[i];
            if (!string.IsNullOrEmpty(k) && catalog.TryGetValue(k, out var hit) && hit != null)
            {
                baseTpl = hit;
                break;
            }
        }
        if (baseTpl == null) return instanceBo;

        var merged = (JObject)baseTpl.DeepClone();
        foreach (var prop in instanceBo.Properties())
        {
            if (prop.Value != null && prop.Value.Type != JTokenType.Null)
            {
                merged[prop.Name] = prop.Value;
            }
        }
        return merged;
    }

    private void ApplySyncedVisualAndTextHandles(
        List<CardVisualBinding> visuals,
        List<CardTextOverride> texts,
        bool isActiveBinding,
        long expectedGeneration,
        string multiEnchantSignature = null)
    {
        var visualReg = BazaarLauncherPlugin.Host?.VisualRegistry;
        var l10nReg = BazaarLauncherPlugin.Host?.LocalizationRegistry;
        string effectiveMultiSig = isActiveBinding
            ? (multiEnchantSignature ?? BuildMultiEnchantmentSignature(CurrentMaxEnchantmentSlots, _multiEnchantments))
            : string.Empty;
        string nextSignature = BuildBindingsSignature(visuals, texts, effectiveMultiSig);

        bool multiEnchantChanged = false;
        bool handlesUpdated = false;
        lock (_sync)
        {
            if (!IsSyncGenerationCurrent(expectedGeneration)) return;

            var targetVisualList = isActiveBinding ? _syncedActiveBindingHandles : _syncedVisualHandles;
            bool oldEmpty = targetVisualList.Count == 0
                && (isActiveBinding ? _syncedSystemActiveBindingHandles.Count == 0 : _syncedCardTextHandles.Count == 0);
            bool newEmpty = (visuals == null || visuals.Count == 0) && (texts == null || texts.Count == 0);
            string prevSignature = isActiveBinding ? _lastAppliedActiveSignature : _lastAppliedManifestSignature;
            multiEnchantChanged = isActiveBinding
                && !string.Equals(_lastMultiEnchantSignature, effectiveMultiSig, StringComparison.Ordinal);

            // 新旧均为空或内容签名一致且对应句柄仍存活：仅当多附魔侧带也未变化时才早退；
            // 只要 multiEnchantChanged == true，即使在 0-Mod 纯原版局（oldEmpty && newEmpty）也绝不早退，
            // 必须失效视觉/Tooltip/Legend 缓存并刷新主线程活跃卡牌提示。
            if (oldEmpty && newEmpty)
            {
                if (isActiveBinding)
                {
                    _lastAppliedActiveSignature = nextSignature;
                    if (!multiEnchantChanged) return;
                    _lastMultiEnchantSignature = effectiveMultiSig;
                }
                else
                {
                    _lastAppliedManifestSignature = string.Empty;
                    return;
                }
            }
            else if (!oldEmpty && !newEmpty
                && string.Equals(prevSignature, nextSignature, StringComparison.Ordinal)
                && !multiEnchantChanged)
            {
                return;
            }
            else
            {
                DisposeHandlesLocked(targetVisualList);
                if (isActiveBinding) DisposeHandlesLocked(_syncedSystemActiveBindingHandles);
                else DisposeHandlesLocked(_syncedCardTextHandles);

                if (visualReg != null && visuals != null)
                {
                    foreach (var v in visuals)
                    {
                        var dest = (isActiveBinding && IsSystemBuiltinVisual(v))
                            ? _syncedSystemActiveBindingHandles
                            : targetVisualList;
                        dest.Add(visualReg.RegisterVisualBinding(v));
                    }
                }

                if (l10nReg != null && texts != null)
                {
                    var targetTextList = isActiveBinding ? _syncedActiveBindingHandles : _syncedCardTextHandles;
                    foreach (var t in texts)
                    {
                        var dest = (isActiveBinding && IsSystemBuiltinText(t))
                            ? _syncedSystemActiveBindingHandles
                            : targetTextList;
                        dest.Add(l10nReg.RegisterCardTextOverride(t));
                    }
                }

                if (isActiveBinding)
                {
                    _lastAppliedActiveSignature = nextSignature;
                    _lastMultiEnchantSignature = effectiveMultiSig;
                }
                else
                {
                    _lastAppliedManifestSignature = nextSignature;
                }
                handlesUpdated = true;
            }
        }

        visualReg?.InvalidateVisualCache(null);
        if (isActiveBinding)
        {
            bool reapplyVisuals = handlesUpdated;
            bool refreshMultiEnchant = multiEnchantChanged;
            MainThreadDispatcher.Enqueue(() =>
            {
                if (reapplyVisuals)
                {
                    BazaarLauncher.Modules.CustomContentVisualModule.Instance?.ReapplyActiveVisualsOnMainThread();
                }
                if (refreshMultiEnchant)
                {
                    BazaarLauncher.Modules.VanillaRuntimeHotpathPatches.RefreshMultiEnchantmentViewsOnMainThread();
                }
            });
        }
    }

    private static string BuildBindingsSignature(
        List<CardVisualBinding> visuals,
        List<CardTextOverride> texts,
        string multiEnchantSignature = null)
    {
        int vCount = visuals?.Count ?? 0;
        int tCount = texts?.Count ?? 0;
        bool hasMultiSig = !string.IsNullOrEmpty(multiEnchantSignature);
        if (vCount == 0 && tCount == 0 && !hasMultiSig) return string.Empty;

        var sb = new StringBuilder((vCount + tCount) * 256 + (hasMultiSig ? multiEnchantSignature.Length + 16 : 0));
        if (hasMultiSig)
        {
            sb.Append("ME:");
            AppendSigStr(sb, multiEnchantSignature);
        }
        sb.Append('V').Append(vCount).Append(';');
        for (int i = 0; i < vCount; i++)
        {
            var v = visuals[i];
            AppendSigStr(sb, v.ModId);
            AppendSigStr(sb, v.InstanceId);
            AppendSigStr(sb, v.CustomCardId);
            AppendSigStr(sb, v.TemplateId);
            sb.Append((int)v.Target).Append(';');
            AppendSigStr(sb, v.LocalImagePath);
            AppendSigStr(sb, v.ContentSha256);
            AppendSigStr(sb, v.BgArtPath);
            AppendSigStr(sb, v.BgArtSha256);
            sb.Append(v.Priority).Append(';')
              .Append(v.IsPatchOverride ? '1' : '0')
              .Append(v.IsCustomBorrowShell ? '1' : '0')
              .Append(v.DisableParallaxPremium ? '1' : '0')
              .Append(';');
            AppendSigStr(sb, v.SizeOverride);
            AppendMonsterPreviewSig(sb, v.MonsterPreview);
            sb.Append('\n');
        }
        sb.Append('T').Append(tCount).Append(';');
        for (int i = 0; i < tCount; i++)
        {
            var t = texts[i];
            AppendSigStr(sb, t.ModId);
            AppendSigStr(sb, t.InstanceId);
            AppendSigStr(sb, t.CustomCardId);
            AppendSigStr(sb, t.TemplateId);
            AppendSigStr(sb, t.Locale);
            AppendSigStr(sb, t.Title);
            AppendSigStr(sb, t.TitleEn);
            AppendSigStr(sb, t.Description);
            AppendSigStr(sb, t.DescriptionEn);
            AppendSigStringArray(sb, t.ActiveTooltips);
            AppendSigStringArray(sb, t.ActiveTooltipsEn);
            AppendSigStringArray(sb, t.PassiveTooltips);
            AppendSigStringArray(sb, t.PassiveTooltipsEn);
            AppendSigStringArrayDict(sb, t.EnchantmentTooltips);
            AppendSigStringArrayDict(sb, t.EnchantmentTooltipsEn);
            AppendSigStringArray(sb, t.ExtraDisplayTags);
            AppendSigTierAttributes(sb, t.TierAttributes);
            AppendSigPreviewOps(sb, t.EnchantmentPreviewOps);
            AppendSigCounterDisplays(sb, t.CounterDisplays);
            AppendMonsterPreviewSig(sb, t.MonsterPreview);
            sb.Append(t.IsPatchOverride ? '1' : '0')
              .Append(t.IsCustomBorrowShell ? '1' : '0')
              .Append(t.ReplaceTags ? '1' : '0')
              .Append(t.ClearQuests ? '1' : '0')
              .Append(';');
            AppendSigStr(sb, t.VersionBadge);
            AppendSigStr(sb, t.SizeOverride);
            sb.Append(t.Priority).Append('\n');
        }
        return ComputeSha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static void AppendSigStr(StringBuilder sb, string value)
    {
        if (value == null)
        {
            sb.Append("-1;");
            return;
        }
        sb.Append(value.Length).Append(':').Append(value).Append(';');
    }

    private static void AppendSigStringArray(StringBuilder sb, string[] arr)
    {
        if (arr == null)
        {
            sb.Append("A-1;");
            return;
        }
        sb.Append('A').Append(arr.Length).Append('[');
        for (int i = 0; i < arr.Length; i++)
        {
            AppendSigStr(sb, arr[i]);
        }
        sb.Append("];");
    }

    private static void AppendSigStringArrayDict(StringBuilder sb, Dictionary<string, string[]> dict)
    {
        if (dict == null)
        {
            sb.Append("D-1;");
            return;
        }
        sb.Append('D').Append(dict.Count).Append('{');
        if (dict.Count > 0)
        {
            var keys = new string[dict.Count];
            dict.Keys.CopyTo(keys, 0);
            Array.Sort(keys, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < keys.Length; i++)
            {
                string k = keys[i];
                AppendSigStr(sb, k);
                AppendSigStringArray(sb, dict[k]);
            }
        }
        sb.Append("};");
    }

    private static void AppendSigTierAttributes(StringBuilder sb, Dictionary<string, Dictionary<string, double>> tiers)
    {
        if (tiers == null)
        {
            sb.Append("TA-1;");
            return;
        }
        sb.Append("TA").Append(tiers.Count).Append('{');
        if (tiers.Count > 0)
        {
            var tierKeys = new string[tiers.Count];
            tiers.Keys.CopyTo(tierKeys, 0);
            Array.Sort(tierKeys, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < tierKeys.Length; i++)
            {
                string tk = tierKeys[i];
                AppendSigStr(sb, tk);
                var attrs = tiers[tk];
                if (attrs == null)
                {
                    sb.Append("M-1;");
                    continue;
                }
                sb.Append('M').Append(attrs.Count).Append('{');
                if (attrs.Count > 0)
                {
                    var attrKeys = new string[attrs.Count];
                    attrs.Keys.CopyTo(attrKeys, 0);
                    Array.Sort(attrKeys, StringComparer.OrdinalIgnoreCase);
                    for (int j = 0; j < attrKeys.Length; j++)
                    {
                        string ak = attrKeys[j];
                        AppendSigStr(sb, ak);
                        sb.Append(attrs[ak].ToString("R", CultureInfo.InvariantCulture)).Append(';');
                    }
                }
                sb.Append("};");
            }
        }
        sb.Append("};");
    }

    private static void AppendSigPreviewOps(StringBuilder sb, Dictionary<string, CardPreviewAttrOp[]> opsDict)
    {
        if (opsDict == null)
        {
            sb.Append("PO-1;");
            return;
        }
        sb.Append("PO").Append(opsDict.Count).Append('{');
        if (opsDict.Count > 0)
        {
            var keys = new string[opsDict.Count];
            opsDict.Keys.CopyTo(keys, 0);
            Array.Sort(keys, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < keys.Length; i++)
            {
                string k = keys[i];
                AppendSigStr(sb, k);
                var ops = opsDict[k];
                if (ops == null)
                {
                    sb.Append("O-1;");
                    continue;
                }
                sb.Append('O').Append(ops.Length).Append('[');
                for (int j = 0; j < ops.Length; j++)
                {
                    var op = ops[j];
                    if (op == null)
                    {
                        sb.Append("null;");
                        continue;
                    }
                    AppendSigStr(sb, op.Attribute);
                    AppendSigStr(sb, op.Operation);
                    sb.Append(op.Value.ToString("R", CultureInfo.InvariantCulture)).Append(';');
                    AppendSigStr(sb, op.SourceAttribute);
                    sb.Append(op.SourceMultiplier.HasValue ? op.SourceMultiplier.Value.ToString("R", CultureInfo.InvariantCulture) : "n").Append(';');
                    sb.Append(op.SourceAddOffset.HasValue ? op.SourceAddOffset.Value.ToString("R", CultureInfo.InvariantCulture) : "n").Append(';');
                }
                sb.Append("];");
            }
        }
        sb.Append("};");
    }

    private static void AppendSigCounterDisplays(StringBuilder sb, CardCounterDisplayInfo[] displays)
    {
        if (displays == null)
        {
            sb.Append("CD-1;");
            return;
        }
        sb.Append("CD").Append(displays.Length).Append('[');
        for (int i = 0; i < displays.Length; i++)
        {
            var cd = displays[i];
            if (cd == null)
            {
                sb.Append("null;");
                continue;
            }
            AppendSigStr(sb, cd.LabelZh);
            AppendSigStr(sb, cd.SyncAttribute);
            sb.Append(cd.MaxValue.HasValue ? cd.MaxValue.Value.ToString(CultureInfo.InvariantCulture) : "n").Append(';');
            AppendSigStr(sb, cd.MaxAttr);
            AppendSigStr(sb, cd.ColorHex);
            sb.Append(cd.HideWhenZero ? '1' : '0').Append(';');
            AppendSigStr(sb, cd.Style);
            AppendSigStr(sb, cd.ValueType);
            AppendSigStr(sb, cd.Format);
            AppendSigStr(sb, cd.Unit);
            AppendSigStr(sb, cd.Position);
        }
        sb.Append("];");
    }

    private static void AppendMonsterPreviewSig(StringBuilder sb, CardMonsterPreviewInfo mp)
    {
        if (mp == null)
        {
            sb.Append("MP-1;");
            return;
        }
        sb.Append("MP{");
        AppendSigStr(sb, mp.MonsterId);
        AppendSigStr(sb, mp.NameZh);
        AppendSigStr(sb, mp.NameEn);
        sb.Append(mp.Day).Append(';')
          .Append(mp.Level).Append(';')
          .Append(mp.HealthMax).Append(';');
        AppendSigStr(sb, mp.StartingTier);
        sb.Append(mp.RewardGold).Append(';')
          .Append(mp.RewardXp).Append(';');
        AppendMonsterLoadoutSig(sb, mp.Items);
        AppendMonsterLoadoutSig(sb, mp.Skills);
        sb.Append("};");
    }

    private static void AppendMonsterLoadoutSig(StringBuilder sb, CardMonsterLoadoutItemInfo[] items)
    {
        if (items == null)
        {
            sb.Append("L-1;");
            return;
        }
        sb.Append('L').Append(items.Length).Append('[');
        for (int i = 0; i < items.Length; i++)
        {
            var it = items[i];
            if (it == null)
            {
                sb.Append("null;");
                continue;
            }
            AppendSigStr(sb, it.CardId);
            AppendSigStr(sb, it.WireTemplateId);
            AppendSigStr(sb, it.Tier);
            AppendSigStr(sb, it.Size);
            AppendSigStr(sb, it.Enchantment);
            AppendSigStr(sb, it.TitleZh);
            AppendSigStr(sb, it.TitleEn);
        }
        sb.Append("];");
    }

    private async Task<string> EnsureAssetCachedAsync(string sha256, bool forceDownload, CancellationToken ct)
    {
        if (!SafePathAndZipGuard.TryNormalizeSha256Hex(sha256, out string validSha))
        {
            if (!string.IsNullOrWhiteSpace(sha256))
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[ModSync] 拦截非法资产 SHA-256 哈希：{sha256}");
            }
            return string.Empty;
        }

        // D7-P1-02：优先命中进程内已校验元数据缓存，免重读整个 PNG 文件重算 SHA-256
        if (!forceDownload && _verifiedAssetCache.TryGetValue(validSha, out var cachedMeta))
        {
            try
            {
                var cfi = new FileInfo(cachedMeta.Path);
                if (cfi.Exists && cfi.Length == cachedMeta.Length && cfi.LastWriteTimeUtc.Ticks == cachedMeta.LastWriteTicks)
                {
                    return cachedMeta.Path;
                }
            }
            catch { }
            _verifiedAssetCache.TryRemove(validSha, out _);
        }

        // 命中 Hub 与 Launcher 共享 CAS 资产池（.png / .jpg / .jpeg），平滑兼容旧按服私有目录
        if (!forceDownload)
        {
            string[] probeDirs = { SharedAssetsCacheDir, LegacyServerAssetsCacheDir };
            string[] probeExts = { ".png", ".jpg", ".jpeg" };
            foreach (string dir in probeDirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                foreach (string ext in probeExts)
                {
                    string candidate;
                    try { candidate = SafePathAndZipGuard.ResolveSafeChildPath(dir, validSha + ext); }
                    catch { continue; }
                    if (!File.Exists(candidate)) continue;
                    try
                    {
                        var fi = new FileInfo(candidate);
                        if (fi.Length > 16 && fi.Length <= SafePathAndZipGuard.MaxAssetImageBytes)
                        {
                            byte[] existing = File.ReadAllBytes(candidate);
                            if (existing.Length > 16 && string.Equals(ComputeSha256Hex(existing), validSha, StringComparison.OrdinalIgnoreCase))
                            {
                                _verifiedAssetCache[validSha] = new VerifiedAssetCacheEntry
                                {
                                    Path = candidate,
                                    Length = fi.Length,
                                    LastWriteTicks = fi.LastWriteTimeUtc.Ticks,
                                };
                                return candidate;
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        string baseUrl = NameAuth.GetServerBaseUrl();
        if (string.IsNullOrWhiteSpace(baseUrl)) return string.Empty;

        string tmp = string.Empty;
        try
        {
            using var linked = HttpClientHub.CreateLinkedCts(ct);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/mods/assets/{Uri.EscapeDataString(validSha)}");
            NameAuth.ApplyAuthHeaders(req);

            using var resp = await HttpClientHub.DownloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return string.Empty;

            byte[] bytes = await SafePathAndZipGuard.ReadHttpContentWithLimitAsync(
                resp.Content,
                SafePathAndZipGuard.MaxAssetImageBytes,
                linked.Token).ConfigureAwait(false);
            if (bytes == null || bytes.Length < 16 || bytes.Length > SafePathAndZipGuard.MaxAssetImageBytes)
            {
                return string.Empty;
            }

            // P0-28 方案 A：拦截 WebP 并按魔数选择 .png 或 .jpg 存入统一共享 CAS 池
            if (!Modules.CardTextureCache.IsSupportedImageMagic(bytes))
            {
                if (Modules.CardTextureCache.IsWebpMagic(bytes))
                {
                    BazaarLauncherPlugin.Log?.LogWarning($"[ModSync] 跳过不支持的 WebP 资产 {validSha}（Unity 运行期仅支持 PNG/JPEG）");
                }
                else
                {
                    BazaarLauncherPlugin.Log?.LogWarning($"[ModSync] 跳过非合法 PNG/JPEG 资产 {validSha}");
                }
                return string.Empty;
            }

            string actualSha = ComputeSha256Hex(bytes);
            if (!string.Equals(actualSha, validSha, StringComparison.OrdinalIgnoreCase))
            {
                BazaarLauncherPlugin.Log?.LogWarning($"[ModSync] 图片资产 SHA-256 校验失败: expected={validSha}, actual={actualSha}");
                return string.Empty;
            }

            string finalExt = (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) ? ".jpg" : ".png";
            string targetPath = SafePathAndZipGuard.ResolveSafeChildPath(SharedAssetsCacheDir, validSha + finalExt);
            tmp = targetPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";

            File.WriteAllBytes(tmp, bytes);
            if (File.Exists(targetPath))
            {
                File.Copy(tmp, targetPath, overwrite: true);
                try { File.Delete(tmp); } catch { }
            }
            else
            {
                File.Move(tmp, targetPath);
            }

            try
            {
                var writtenInfo = new FileInfo(targetPath);
                if (writtenInfo.Exists)
                {
                    _verifiedAssetCache[validSha] = new VerifiedAssetCacheEntry
                    {
                        Path = targetPath,
                        Length = writtenInfo.Length,
                        LastWriteTicks = writtenInfo.LastWriteTimeUtc.Ticks,
                    };
                }
            }
            catch { }

            return targetPath;
        }
        catch (Exception ex)
        {
            try { if (!string.IsNullOrEmpty(tmp) && File.Exists(tmp)) File.Delete(tmp); } catch { }
            BazaarLauncherPlugin.Log?.LogWarning($"[ModSync] 下载资产 {validSha} 失败: {ex.Message}");
            return string.Empty;
        }
    }

    private static void AppendCatalogSummary(JArray arr, string defaultType, List<ServerCustomContentItem> list)
    {
        if (arr == null) return;
        foreach (var token in arr)
        {
            if (token is not JObject jo) continue;
            string cid = (string)(jo["customId"] ?? jo["id"]) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(cid)) continue;
            string resolvedTpl = ((string)(jo["standaloneTemplateId"] ?? jo["StandaloneTemplateId"] ?? jo["baseVisualTemplateId"] ?? jo["templateId"]))?.Trim() ?? string.Empty;
            list.Add(new ServerCustomContentItem
            {
                ModId = (string)jo["modId"] ?? "server-mod",
                CustomId = cid,
                StandaloneTemplateId = resolvedTpl,
                BaseVisualTemplateId = resolvedTpl,
                CardType = (string)(jo["cardType"] ?? jo["type"]) ?? defaultType,
                Size = (string)jo["size"] ?? "Medium",
                NameZh = (string)(jo["nameZh"] ?? jo["titleZh"] ?? jo["title"]) ?? cid,
                DescZh = (string)(jo["descZh"] ?? jo["descriptionZh"]) ?? string.Empty,
                ArtSha256 = NormalizeSha((string)(jo["customArtHash"] ?? jo["artSha256"])),
            });
        }
    }

    /// <summary>
    /// 统一映射服务端 VisualTarget（支持 plan_w2a Rev 2 枚举值 ItemArt/SkillIcon/EncounterPortrait/EncounterBackground
    /// 以及兼容别名 "card" / "event" / "monster"）。
    /// </summary>
    internal static CardVisualTarget MapVisualTarget(string explicitTarget, string cardType)
    {
        if (!string.IsNullOrWhiteSpace(explicitTarget))
        {
            string norm = explicitTarget.Trim();
            if (Enum.TryParse<CardVisualTarget>(norm, ignoreCase: true, out var parsed))
            {
                return parsed;
            }
            if (string.Equals(norm, "card", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(cardType, "Skill", StringComparison.OrdinalIgnoreCase)
                    ? CardVisualTarget.SkillIcon
                    : CardVisualTarget.ItemArt;
            }
            if (string.Equals(norm, "event", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(norm, "monster", StringComparison.OrdinalIgnoreCase))
            {
                return CardVisualTarget.EncounterPortrait;
            }
        }

        if (string.Equals(cardType, "Skill", StringComparison.OrdinalIgnoreCase))
        {
            return CardVisualTarget.SkillIcon;
        }
        if (cardType != null &&
            (cardType.IndexOf("Encounter", StringComparison.OrdinalIgnoreCase) >= 0 ||
             string.Equals(cardType, "Event", StringComparison.OrdinalIgnoreCase)))
        {
            return CardVisualTarget.EncounterPortrait;
        }
        return CardVisualTarget.ItemArt;
    }

    internal static Dictionary<string, string[]> ParseEnchantTooltipsMap(JObject enchObj)
    {
        if (enchObj == null) return null;
        var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var ep in enchObj.Properties())
        {
            if (ep.Value == null) continue;
            if (ep.Value.Type == JTokenType.String)
            {
                string single = ep.Value.Value<string>();
                if (!string.IsNullOrWhiteSpace(single))
                {
                    map[ep.Name] = new[] { single.Trim() };
                }
            }
            else
            {
                var arr = ReadStringArray(ep.Value);
                if (arr != null && arr.Length > 0) map[ep.Name] = arr;
            }
        }
        return map.Count > 0 ? map : null;
    }

    internal static CardMonsterPreviewInfo ParseMonsterPreview(JObject mpObj)
    {
        if (mpObj == null) return null;
        var info = new CardMonsterPreviewInfo
        {
            MonsterId = ((string)mpObj["monsterId"])?.Trim() ?? string.Empty,
            NameZh = ((string)mpObj["nameZh"])?.Trim() ?? string.Empty,
            NameEn = ((string)mpObj["nameEn"])?.Trim(),
            Day = (int?)mpObj["day"] ?? 0,
            Level = (int?)mpObj["level"] ?? 0,
            HealthMax = (int?)mpObj["healthMax"] ?? 0,
            StartingTier = ((string)mpObj["startingTier"])?.Trim() ?? "Bronze",
            RewardGold = (int?)(mpObj["rewardGold"] ?? mpObj["goldReward"]) ?? 0,
            RewardXp = (int?)(mpObj["rewardXp"] ?? mpObj["xpReward"]) ?? 0,
            Items = ParseMonsterLoadoutArray(mpObj["items"] as JArray ?? mpObj["boardItems"] as JArray),
            Skills = ParseMonsterLoadoutArray(mpObj["skills"] as JArray ?? mpObj["boardSkills"] as JArray),
        };
        if (info.HealthMax <= 0 && info.Items.Length == 0 && info.Skills.Length == 0 && info.Level <= 0)
        {
            return null;
        }
        return info;
    }

    private static CardMonsterLoadoutItemInfo[] ParseMonsterLoadoutArray(JArray arr)
    {
        if (arr == null || arr.Count == 0) return Array.Empty<CardMonsterLoadoutItemInfo>();
        var list = new List<CardMonsterLoadoutItemInfo>(arr.Count);
        foreach (var token in arr)
        {
            if (token is not JObject jo) continue;
            string cardId = ((string)(jo["cardId"] ?? jo["customCardId"] ?? jo["templateId"]))?.Trim() ?? string.Empty;
            string wireId = ((string)(jo["wireTemplateId"] ?? jo["templateId"]))?.Trim();
            if (string.IsNullOrEmpty(cardId) && string.IsNullOrEmpty(wireId)) continue;
            list.Add(new CardMonsterLoadoutItemInfo
            {
                CardId = cardId,
                WireTemplateId = wireId,
                Tier = ((string)jo["tier"])?.Trim() ?? "Bronze",
                Size = ((string)jo["size"])?.Trim(),
                Enchantment = ((string)jo["enchantment"])?.Trim(),
                TitleZh = ((string)jo["titleZh"])?.Trim(),
                TitleEn = ((string)jo["titleEn"])?.Trim(),
            });
        }
        return list.ToArray();
    }

    private static string[] ReadStringArray(JToken token)
    {
        if (token is not JArray arr || arr.Count == 0) return null;
        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            string s = item?.ToString();
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static string NormalizeSha(string raw)
    {
        return SafePathAndZipGuard.TryNormalizeSha256Hex(raw, out string validSha)
            ? validSha
            : string.Empty;
    }

    private static string ComputeSha256Hex(byte[] bytes)
    {
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(bytes);
        var sb = new StringBuilder(hash.Length * 2);
        for (int i = 0; i < hash.Length; i++)
        {
            sb.Append(hash[i].ToString("x2"));
        }
        return sb.ToString();
    }

    private static void AtomicWriteText(string path, string content)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        if (File.Exists(path))
        {
            File.Copy(tmp, path, overwrite: true);
            try { File.Delete(tmp); } catch { }
        }
        else
        {
            File.Move(tmp, path);
        }
    }

    private static void DisposeHandlesLocked(List<IDisposable> handles)
    {
        for (int i = handles.Count - 1; i >= 0; i--)
        {
            try { handles[i]?.Dispose(); } catch { }
        }
        handles.Clear();
    }
}
