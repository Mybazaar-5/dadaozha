using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BazaarLauncher.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher;

/// <summary>
/// PC 端海量技能栏溢出样式优化（Wave173）：
/// - 3D 技能盘维持原版 40 格（4×5）清晰原寸，不再把 50~200 个技能硬压缩成蚂蚁点；
/// - 局内技能数 >= 12 时在底部技能栏旁提供紧凑「全部技能 (N)」入口，超过 40 时自动升级为醒目鎏金「+N · 全部技能」按钮；
/// - 点击弹出独立整洁的「全部技能总览」面板（原版技能图标 / 品质色标 / 本地化中文名与效果说明 / 品质筛选 / 中文搜索 / 分页滚动），
///   完全只读原版数据，零 Harmony Hook、零入侵原版状态机，ESC 或点空白即关，切场景/拖拽自动避让。
/// </summary>
internal sealed partial class CustomGameplayUI
{
    /// <summary>3D 技能盘清晰可视上限（对齐 GameModeCatalog.SkillBoardVisibleCap = 40）。</summary>
    internal const int SkillBoardVisibleCap = 40;

    /// <summary>局内展示「全部技能」快捷入口按钮的技能数阈值（对齐 GameModeCatalog.SkillOverviewQuickEntryThreshold = 12）。</summary>
    internal const int SkillOverviewQuickEntryThreshold = 12;

    /// <summary>技能总览单页最大卡片数（2 列 × 12 行，200+ 技能翻页零卡顿）。</summary>
    internal const int SkillOverviewPageSize = 24;

    internal readonly struct SkillOverflowBadgeState
    {
        public readonly int TotalSkills;
        public readonly int VisibleOnBoardCount;
        public readonly int OverflowCount;
        public readonly bool ShouldShowButton;
        public readonly bool IsOverflowAlert;
        public readonly string ButtonLabel;

        public SkillOverflowBadgeState(
            int totalSkills,
            int visibleOnBoardCount,
            int overflowCount,
            bool shouldShowButton,
            bool isOverflowAlert,
            string buttonLabel)
        {
            TotalSkills = totalSkills;
            VisibleOnBoardCount = visibleOnBoardCount;
            OverflowCount = overflowCount;
            ShouldShowButton = shouldShowButton;
            IsOverflowAlert = isOverflowAlert;
            ButtonLabel = buttonLabel ?? string.Empty;
        }
    }

    internal sealed class SkillOverviewItemModel
    {
        public string InstanceId = string.Empty;
        public string TemplateId = string.Empty;
        public string TitleZh = string.Empty;
        public string DescriptionZh = string.Empty;
        public string TierKey = "Bronze";
        public int TierRank = 1;
        public bool IsHextech;
        public bool IsOverflowSlot;
        public int BoardOrder;
        public Texture IconTexture;
    }

    /// <summary>计算技能栏旁入口按钮的展示态与溢出文案（纯托管逻辑，供双端对齐与单测验证）。</summary>
    internal static SkillOverflowBadgeState ComputeSkillOverflowBadgeState(int totalSkills)
    {
        int safeTotal = Math.Max(0, totalSkills);
        int visible = Math.Min(safeTotal, SkillBoardVisibleCap);
        int overflow = Math.Max(0, safeTotal - SkillBoardVisibleCap);
        if (overflow > 0)
        {
            return new SkillOverflowBadgeState(
                totalSkills: safeTotal,
                visibleOnBoardCount: visible,
                overflowCount: overflow,
                shouldShowButton: true,
                isOverflowAlert: true,
                buttonLabel: $"+{overflow} · 全部技能");
        }
        if (safeTotal >= SkillOverviewQuickEntryThreshold)
        {
            return new SkillOverflowBadgeState(
                totalSkills: safeTotal,
                visibleOnBoardCount: visible,
                overflowCount: 0,
                shouldShowButton: true,
                isOverflowAlert: false,
                buttonLabel: $"全部技能 ({safeTotal})");
        }
        return new SkillOverflowBadgeState(
            totalSkills: safeTotal,
            visibleOnBoardCount: visible,
            overflowCount: 0,
            shouldShowButton: false,
            isOverflowAlert: false,
            buttonLabel: string.Empty);
    }

    internal static int ResolveSkillTierRank(string tierKey)
    {
        if (string.IsNullOrWhiteSpace(tierKey)) return 1;
        string t = tierKey.Trim();
        if (string.Equals(t, "Legendary", StringComparison.OrdinalIgnoreCase)) return 5;
        if (string.Equals(t, "Diamond", StringComparison.OrdinalIgnoreCase)) return 4;
        if (string.Equals(t, "Gold", StringComparison.OrdinalIgnoreCase)) return 3;
        if (string.Equals(t, "Silver", StringComparison.OrdinalIgnoreCase)) return 2;
        return 1;
    }

    internal static string NormalizeSkillTierKey(string rawTier)
    {
        if (string.IsNullOrWhiteSpace(rawTier)) return "Bronze";
        string t = rawTier.Trim();
        if (string.Equals(t, "Legendary", StringComparison.OrdinalIgnoreCase)) return "Legendary";
        if (string.Equals(t, "Diamond", StringComparison.OrdinalIgnoreCase)) return "Diamond";
        if (string.Equals(t, "Gold", StringComparison.OrdinalIgnoreCase)) return "Gold";
        if (string.Equals(t, "Silver", StringComparison.OrdinalIgnoreCase)) return "Silver";
        return "Bronze";
    }

    /// <summary>按品质/溢出筛选、中文搜索词过滤并按高品质优先排序（纯托管逻辑）。</summary>
    internal static List<SkillOverviewItemModel> FilterAndSortSkillOverviewItems(
        IReadOnlyList<SkillOverviewItemModel> source,
        string tierFilter,
        string searchText)
    {
        var result = new List<SkillOverviewItemModel>(source?.Count ?? 0);
        if (source == null || source.Count == 0) return result;

        string filter = string.IsNullOrWhiteSpace(tierFilter) ? "All" : tierFilter.Trim();
        string query = string.IsNullOrWhiteSpace(searchText) ? string.Empty : searchText.Trim();

        for (int i = 0; i < source.Count; i++)
        {
            var item = source[i];
            if (item == null) continue;

            if (!string.Equals(filter, "All", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(filter, "Overflow", StringComparison.OrdinalIgnoreCase))
                {
                    if (!item.IsOverflowSlot) continue;
                }
                else if (string.Equals(filter, "Hextech", StringComparison.OrdinalIgnoreCase))
                {
                    if (!item.IsHextech) continue;
                }
                else if (!string.Equals(item.TierKey, filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (query.Length > 0)
            {
                bool hitTitle = !string.IsNullOrEmpty(item.TitleZh)
                    && item.TitleZh.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                bool hitDesc = !string.IsNullOrEmpty(item.DescriptionZh)
                    && item.DescriptionZh.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!hitTitle && !hitDesc) continue;
            }

            result.Add(item);
        }

        result.Sort((a, b) =>
        {
            int cmp = b.TierRank.CompareTo(a.TierRank);
            if (cmp != 0) return cmp;
            cmp = a.BoardOrder.CompareTo(b.BoardOrder);
            if (cmp != 0) return cmp;
            return string.Compare(a.TitleZh, b.TitleZh, StringComparison.OrdinalIgnoreCase);
        });
        return result;
    }

    /// <summary>分页切片钳制计算（纯托管逻辑）。</summary>
    internal static (int ClampedPage, int TotalPages, int StartIndex, int Count) ComputeSkillOverviewPageSlice(
        int filteredCount,
        int requestedPage,
        int pageSize = SkillOverviewPageSize)
    {
        int safePageSize = Math.Max(1, pageSize);
        if (filteredCount <= 0) return (0, 1, 0, 0);
        int totalPages = (filteredCount + safePageSize - 1) / safePageSize;
        int clampedPage = Math.Clamp(requestedPage, 0, totalPages - 1);
        int start = clampedPage * safePageSize;
        int count = Math.Min(safePageSize, filteredCount - start);
        return (clampedPage, totalPages, start, count);
    }

    // ── 运行时只读反射缓存（零 Harmony Hook）─────────────────────────────────
    private static bool _skillReflInit;
    private static MethodInfo _spmGetOrderedProxiesMethod;
    private static PropertyInfo _proxyCardProp;
    private static PropertyInfo _proxyTierProp;
    private static PropertyInfo _proxyTooltipDataProp;
    private static PropertyInfo _proxyIconTexProp;
    private static PropertyInfo _cardInstanceIdProp;
    private static PropertyInfo _cardTemplateIdProp;
    private static PropertyInfo _cardTierProp;
    private static MethodInfo _tooltipCreateMethod;
    private static MethodInfo _tooltipGetTitleMethod;
    private static MethodInfo _tooltipBuildDescMethod;
    private static PropertyInfo _cardCtrlIsDraggingProp;

    private static void EnsureSkillOverviewReflection()
    {
        if (_skillReflInit) return;
        _skillReflInit = true;
        try
        {
            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            var spmType = GameInspector.FindTypeSafe("TheBazaar.SkillPresentationManager", "SkillPresentationManager");
            if (spmType != null)
            {
                _spmGetOrderedProxiesMethod = spmType.GetMethod("GetOrderedSkillProxies", anyInst, null, Type.EmptyTypes, null);
            }

            var proxyType = GameInspector.FindTypeSafe("TheBazaar.SkillProxyRenderer", "SkillProxyRenderer");
            if (proxyType != null)
            {
                _proxyCardProp = proxyType.GetProperty("Card", anyInst);
                _proxyTierProp = proxyType.GetProperty("Tier", anyInst);
                _proxyTooltipDataProp = proxyType.GetProperty("TooltipData", anyInst);
                _proxyIconTexProp = proxyType.GetProperty("CurrentSkillIconTexture", anyInst);
            }

            var cardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.Card");
            if (cardType != null)
            {
                _cardInstanceIdProp = cardType.GetProperty("InstanceId", anyInst);
                _cardTemplateIdProp = cardType.GetProperty("TemplateId", anyInst);
                _cardTierProp = cardType.GetProperty("Tier", anyInst);
            }

            var tooltipType = GameInspector.FindTypeSafe("TheBazaar.Tooltips.CardTooltipData", "CardTooltipData");
            if (tooltipType != null)
            {
                if (cardType != null)
                {
                    _tooltipCreateMethod = tooltipType.GetMethod("CreateCardTooltipData", anyStatic, null, new[] { cardType }, null);
                }
                _tooltipGetTitleMethod = tooltipType.GetMethod("GetTitle", anyInst, null, Type.EmptyTypes, null);
                _tooltipBuildDescMethod = tooltipType.GetMethod("BuildCombinedEffectDescription", anyInst, null, Type.EmptyTypes, null);
            }

            var cardCtrlType = GameInspector.FindTypeSafe("TheBazaar.CardController", "CardController");
            if (cardCtrlType != null)
            {
                _cardCtrlIsDraggingProp = cardCtrlType.GetProperty("IsAnyCardDragging", anyStatic);
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CustomGameplayUI.SkillOverview.Refl", ex);
        }
    }

    private static bool IsAnyVanillaCardDraggingSafe()
    {
        EnsureSkillOverviewReflection();
        try
        {
            return _cardCtrlIsDraggingProp?.GetValue(null) is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>轻量读取当前局内玩家已拥有技能总数（零分配快路径，供 HUD 节流更新 +N 入口按钮）。</summary>
    private static int ReadCurrentPlayerSkillCountFast()
    {
        EnsureSkillOverviewReflection();
        int countFromSpm = 0;
        try
        {
            object spm = GameInspector.GetDataPlayerSpm();
            if (spm != null && !(spm is UnityEngine.Object uo && uo == null) && _spmGetOrderedProxiesMethod != null)
            {
                if (_spmGetOrderedProxiesMethod.Invoke(spm, null) is ICollection col)
                {
                    countFromSpm = col.Count;
                }
            }
        }
        catch { }

        int countFromSockets = 0;
        try
        {
            var sockets = GameInspector.GetDataSkillSockets();
            if (sockets != null)
            {
                foreach (DictionaryEntry de in sockets)
                {
                    if (de.Value != null) countFromSockets++;
                }
            }
        }
        catch { }

        return Math.Max(countFromSpm, countFromSockets);
    }

    /// <summary>采集当前玩家全部已拥有技能（优先读 SkillProxyRenderer 获取原版已加载图标与 TooltipData，再由 SkillSockets 补全 200+ 超额技能）。</summary>
    private List<SkillOverviewItemModel> CollectCurrentPlayerSkillsSnapshot()
    {
        EnsureSkillOverviewReflection();
        var items = new List<SkillOverviewItemModel>(64);
        var seenInstanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. 主源：PlayerSkillPresentationManager.GetOrderedSkillProxies()
        try
        {
            object spm = GameInspector.GetDataPlayerSpm();
            if (spm != null && !(spm is UnityEngine.Object uo && uo == null) && _spmGetOrderedProxiesMethod != null)
            {
                if (_spmGetOrderedProxiesMethod.Invoke(spm, null) is IEnumerable proxies)
                {
                    int idx = 0;
                    foreach (object proxy in proxies)
                    {
                        if (proxy == null || (proxy is UnityEngine.Object puo && puo == null)) continue;
                        object card = _proxyCardProp?.GetValue(proxy);
                        string iid = _cardInstanceIdProp?.GetValue(card)?.ToString() ?? string.Empty;
                        string tid = _cardTemplateIdProp?.GetValue(card)?.ToString() ?? string.Empty;
                        string rawTier = (_proxyTierProp?.GetValue(proxy) ?? _cardTierProp?.GetValue(card))?.ToString() ?? "Bronze";
                        object tooltip = _proxyTooltipDataProp?.GetValue(proxy);
                        if (tooltip == null && card != null && _tooltipCreateMethod != null)
                        {
                            try { tooltip = _tooltipCreateMethod.Invoke(null, new[] { card }); } catch { }
                        }
                        Texture icon = _proxyIconTexProp?.GetValue(proxy) as Texture;

                        string title = ExtractTooltipTitleSafe(tooltip, tid);
                        string desc = ExtractTooltipDescriptionSafe(tooltip);
                        string normTier = NormalizeSkillTierKey(rawTier);

                        var model = new SkillOverviewItemModel
                        {
                            InstanceId = iid,
                            TemplateId = tid,
                            TitleZh = title,
                            DescriptionZh = desc,
                            TierKey = normTier,
                            TierRank = ResolveSkillTierRank(normTier),
                            IsHextech = IsHextechSkillCard(tid),
                            IsOverflowSlot = idx >= SkillBoardVisibleCap,
                            BoardOrder = idx,
                            IconTexture = icon,
                        };
                        items.Add(model);
                        if (!string.IsNullOrEmpty(iid)) seenInstanceIds.Add(iid);
                        idx++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CustomGameplayUI.SkillOverview.CollectSpm", ex);
        }

        // 2. 补漏源：Data.SkillSockets（防止 200+ 极端长局超出 3D 代理列表上限导致遗漏）
        try
        {
            var sockets = GameInspector.GetDataSkillSockets();
            if (sockets != null)
            {
                foreach (DictionaryEntry de in sockets)
                {
                    object card = de.Value;
                    if (card == null) continue;
                    string iid = _cardInstanceIdProp?.GetValue(card)?.ToString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(iid) && !seenInstanceIds.Add(iid)) continue;

                    string tid = _cardTemplateIdProp?.GetValue(card)?.ToString() ?? string.Empty;
                    string rawTier = _cardTierProp?.GetValue(card)?.ToString() ?? "Bronze";
                    object tooltip = null;
                    if (_tooltipCreateMethod != null)
                    {
                        try { tooltip = _tooltipCreateMethod.Invoke(null, new[] { card }); } catch { }
                    }
                    string normTier = NormalizeSkillTierKey(rawTier);
                    int order = items.Count;
                    items.Add(new SkillOverviewItemModel
                    {
                        InstanceId = iid,
                        TemplateId = tid,
                        TitleZh = ExtractTooltipTitleSafe(tooltip, tid),
                        DescriptionZh = ExtractTooltipDescriptionSafe(tooltip),
                        TierKey = normTier,
                        TierRank = ResolveSkillTierRank(normTier),
                        IsHextech = IsHextechSkillCard(tid),
                        IsOverflowSlot = order >= SkillBoardVisibleCap,
                        BoardOrder = order,
                        IconTexture = null,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            DiagLog.SwallowOnce("CustomGameplayUI.SkillOverview.CollectSockets", ex);
        }

        return items;
    }

    private bool IsHextechSkillCard(string templateId)
    {
        if (string.IsNullOrWhiteSpace(templateId)) return false;
        if (ModContentSyncClient.IsRfc4122UuidV5(templateId)) return true;
        if (_activeRunHextechDetails != null)
        {
            for (int i = 0; i < _activeRunHextechDetails.Count; i++)
            {
                var d = _activeRunHextechDetails[i];
                if (d != null && string.Equals(d.Id, templateId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private string ExtractTooltipTitleSafe(object tooltipData, string templateId)
    {
        try
        {
            if (tooltipData != null && _tooltipGetTitleMethod != null)
            {
                string raw = _tooltipGetTitleMethod.Invoke(tooltipData, null) as string;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return raw.Replace("\r", "").Replace("\n", " · ").Trim();
                }
            }
        }
        catch { }

        // 回退查已同步技能目录
        if (!string.IsNullOrWhiteSpace(templateId) && _catalog?.Skills != null)
        {
            for (int i = 0; i < _catalog.Skills.Count; i++)
            {
                var s = _catalog.Skills[i];
                if (s != null && string.Equals(s.Id, templateId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.NameZh))
                {
                    return s.NameZh.Trim();
                }
            }
        }
        return string.IsNullOrWhiteSpace(templateId) ? "未知技能" : templateId;
    }

    private static string ExtractTooltipDescriptionSafe(object tooltipData)
    {
        try
        {
            if (tooltipData != null && _tooltipBuildDescMethod != null)
            {
                string raw = _tooltipBuildDescMethod.Invoke(tooltipData, null) as string;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    // 压缩连续空行，保持卡片内部紧凑易读
                    string cleaned = raw.Replace("\r", "").Trim();
                    while (cleaned.Contains("\n\n\n"))
                    {
                        cleaned = cleaned.Replace("\n\n\n", "\n\n");
                    }
                    return cleaned;
                }
            }
        }
        catch { }
        return "（详情请悬停盘面技能查看）";
    }

    private static Color GetSkillTierBorderColor(string tierKey)
    {
        if (string.Equals(tierKey, "Legendary", StringComparison.OrdinalIgnoreCase)) return new Color(0.96f, 0.56f, 0.24f, 1f);
        if (string.Equals(tierKey, "Diamond", StringComparison.OrdinalIgnoreCase)) return new Color(0.45f, 0.86f, 0.98f, 1f);
        if (string.Equals(tierKey, "Gold", StringComparison.OrdinalIgnoreCase)) return new Color(0.95f, 0.78f, 0.30f, 1f);
        if (string.Equals(tierKey, "Silver", StringComparison.OrdinalIgnoreCase)) return new Color(0.76f, 0.82f, 0.90f, 1f);
        return new Color(0.76f, 0.52f, 0.34f, 1f);
    }

    private static string GetSkillTierBadgeHex(string tierKey)
    {
        if (string.Equals(tierKey, "Legendary", StringComparison.OrdinalIgnoreCase)) return "#FB923C";
        if (string.Equals(tierKey, "Diamond", StringComparison.OrdinalIgnoreCase)) return "#67E8F9";
        if (string.Equals(tierKey, "Gold", StringComparison.OrdinalIgnoreCase)) return "#FCD34D";
        if (string.Equals(tierKey, "Silver", StringComparison.OrdinalIgnoreCase)) return "#CBD5E1";
        return "#D69E72";
    }

    // ── uGUI 入口按钮与独立总览弹窗控件 ──────────────────────────────────────
    private NativeUguiFactory.ButtonHandle _skillOverflowEntryBtn;
    private RectTransform _skillOverflowEntryRt;
    private string _lastSkillOverflowKey = string.Empty;

    private Canvas _skillOverviewCanvas;
    private GraphicRaycaster _skillOverviewRaycaster;
    private GameObject _skillOverviewRoot;
    private RectTransform _skillOverviewWindowRt;
    private TextMeshProUGUI _skillOverviewSummaryText;
    private TMP_InputField _skillOverviewSearchInput;
    private readonly List<(string FilterKey, string LabelZh, NativeUguiFactory.ButtonHandle Btn)> _skillOverviewFilterBtns = new();
    private NativeUguiFactory.ScrollViewHandle _skillOverviewScroll;
    private GameObject _skillOverviewPagerRow;
    private NativeUguiFactory.ButtonHandle _skillOverviewPrevBtn;
    private NativeUguiFactory.ButtonHandle _skillOverviewNextBtn;
    private TextMeshProUGUI _skillOverviewPageText;

    private bool _skillOverviewBuilt;
    private bool _skillOverviewOpen;
    private string _skillOverviewTierFilter = "All";
    private string _skillOverviewSearch = string.Empty;
    private int _skillOverviewPage;
    private List<SkillOverviewItemModel> _skillOverviewSnapshot = new();

    internal bool IsSkillOverviewOpen => _skillOverviewOpen;

    private void BuildSkillOverflowHudEntryButton()
    {
        if (_safeViewportRoot == null || _skillOverflowEntryBtn != null) return;
        _skillOverflowEntryBtn = _ui.CreateButton(
            "BtnSkillOverflowEntry",
            _safeViewportRoot,
            "全部技能",
            13f,
            NativeUguiFactory.ColSubCardBg,
            NativeUguiFactory.ColGoldBtnHover,
            NativeUguiFactory.ColGold,
            OpenSkillOverviewPanel,
            borderColor: NativeUguiFactory.ColGoldDim,
            fontStyle: FontStyles.Bold,
            padH: 10,
            padV: 4);
        _skillOverflowEntryRt = (RectTransform)_skillOverflowEntryBtn.Root.transform;
        _skillOverflowEntryRt.anchorMin = new Vector2(1f, 0f);
        _skillOverflowEntryRt.anchorMax = new Vector2(1f, 0f);
        _skillOverflowEntryRt.pivot = new Vector2(1f, 0f);
        _skillOverflowEntryRt.anchoredPosition = new Vector2(-18f, 16f);
        _skillOverflowEntryRt.sizeDelta = new Vector2(138f, 34f);
        _skillOverflowEntryBtn.Root.SetActive(false);
    }

    private void RefreshSkillOverflowHudEntry(bool inRun, bool inCombat, float safeW, float safeH)
    {
        if (_skillOverflowEntryBtn == null) return;

        // 拖拽卡牌中若技能总览正开着，自动收起避免卡手；回大厅/非局内自动关闭
        if (_skillOverviewOpen && (!inRun || IsAnyVanillaCardDraggingSafe()))
        {
            CloseSkillOverviewPanel();
        }

        if (!inRun || _isOpen || _showPreRunPrompt)
        {
            if (_skillOverflowEntryBtn.Root.activeSelf)
            {
                _skillOverflowEntryBtn.Root.SetActive(false);
            }
            _lastSkillOverflowKey = string.Empty;
            return;
        }

        int totalSkills = ReadCurrentPlayerSkillCountFast();
        var state = ComputeSkillOverflowBadgeState(totalSkills);
        bool show = state.ShouldShowButton && !_skillOverviewOpen;
        if (_skillOverflowEntryBtn.Root.activeSelf != show)
        {
            _skillOverflowEntryBtn.Root.SetActive(show);
        }
        if (!show) return;

        string key = $"{state.TotalSkills}|{state.OverflowCount}|{state.IsOverflowAlert}|{inCombat}|{Mathf.RoundToInt(safeW)}|{Mathf.RoundToInt(safeH)}";
        if (string.Equals(_lastSkillOverflowKey, key, StringComparison.Ordinal)) return;
        _lastSkillOverflowKey = key;

        _skillOverflowEntryBtn.Label.text = state.ButtonLabel;
        if (state.IsOverflowAlert)
        {
            NativeUguiFactory.ApplyButtonColors(
                _skillOverflowEntryBtn.Button,
                NativeUguiFactory.ColGoldBtn,
                NativeUguiFactory.ColGoldBtnHover);
            _skillOverflowEntryBtn.Label.color = Color.white;
            if (_skillOverflowEntryBtn.Border != null)
            {
                _skillOverflowEntryBtn.Border.color = NativeUguiFactory.ColGold;
            }
            _skillOverflowEntryRt.sizeDelta = new Vector2(150f, 36f);
        }
        else
        {
            NativeUguiFactory.ApplyButtonColors(
                _skillOverflowEntryBtn.Button,
                new Color(0.11f, 0.10f, 0.16f, 0.94f),
                NativeUguiFactory.ColBtnHover);
            _skillOverflowEntryBtn.Label.color = NativeUguiFactory.ColGold;
            if (_skillOverflowEntryBtn.Border != null)
            {
                _skillOverflowEntryBtn.Border.color = NativeUguiFactory.ColGoldDim;
            }
            _skillOverflowEntryRt.sizeDelta = new Vector2(128f, 32f);
        }
    }

    private void EnsureSkillOverviewBuilt()
    {
        if (_skillOverviewBuilt) return;
        _skillOverviewBuilt = true;
        EnsureHudBuilt();

        _skillOverviewCanvas = _ui.CreateOverlayCanvas("SkillOverviewCanvas", _uiRootGo.transform, sortingOrder: 528);
        _skillOverviewRaycaster = _skillOverviewCanvas.GetComponent<GraphicRaycaster>();

        // 根容器 + 同级暗色点击遮罩（与窗口同级兄弟，防止点窗口内部冒泡误关窗）
        _skillOverviewRoot = new GameObject("SkillOverviewRoot", typeof(RectTransform));
        _skillOverviewRoot.transform.SetParent(_skillOverviewCanvas.transform, worldPositionStays: false);
        NativeUguiFactory.StretchFill((RectTransform)_skillOverviewRoot.transform);

        var backdropGo = _ui.CreateBox("Backdrop", _skillOverviewRoot.transform, NativeUguiFactory.ColBackdrop, rounded: false, raycastTarget: true);
        NativeUguiFactory.StretchFill((RectTransform)backdropGo.transform);
        var backdropBtn = backdropGo.AddComponent<Button>();
        backdropBtn.transition = Selectable.Transition.None;
        backdropBtn.onClick.AddListener(CloseSkillOverviewPanel);

        // 居中总览窗口
        var winGo = _ui.CreateCard("SkillOverviewWindow", _skillOverviewRoot.transform, NativeUguiFactory.ColPanelBg, NativeUguiFactory.ColGold, padH: 16, padV: 14, spacing: 8f);
        _skillOverviewWindowRt = (RectTransform)winGo.transform;
        _skillOverviewWindowRt.anchorMin = new Vector2(0.5f, 0.5f);
        _skillOverviewWindowRt.anchorMax = new Vector2(0.5f, 0.5f);
        _skillOverviewWindowRt.pivot = new Vector2(0.5f, 0.5f);
        _skillOverviewWindowRt.sizeDelta = new Vector2(1060f, 720f);
        var winVlg = winGo.GetComponent<VerticalLayoutGroup>();
        if (winVlg != null) winVlg.childForceExpandHeight = false;

        // 顶栏：标题 + 实时计数 + 刷新 + 关闭
        var hdrRow = _ui.CreateHorizontalRow("Header", winGo.transform, spacing: 8f);
        NativeUguiFactory.SetLayout(hdrRow, flexW: 1f, minH: 34f, prefH: 34f);
        var titleTxt = _ui.CreateText("Title", hdrRow.transform, "全部技能总览", 18f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(titleTxt.gameObject, minW: 120f, prefW: 132f, minH: 30f);

        _skillOverviewSummaryText = _ui.CreateText("Summary", hdrRow.transform, "", 13f, NativeUguiFactory.ColEmeraldText, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(_skillOverviewSummaryText.gameObject, flexW: 1f, minH: 30f);

        var btnRefresh = _ui.CreateButton("BtnRefreshSkills", hdrRow.transform, "刷新", 12.5f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
            () => RefreshSkillOverviewSnapshotAndRender(resetPage: false),
            borderColor: NativeUguiFactory.ColGoldDim, padH: 10, padV: 3);
        NativeUguiFactory.SetLayout(btnRefresh.Root, minW: 66f, prefW: 72f, minH: 30f);

        var btnClose = _ui.CreateButton("BtnCloseSkills", hdrRow.transform, "关闭 (ESC)", 12.5f,
            NativeUguiFactory.ColDangerBg, new Color(0.56f, 0.16f, 0.18f, 1f), NativeUguiFactory.ColCream,
            CloseSkillOverviewPanel,
            borderColor: NativeUguiFactory.ColDangerBorder, fontStyle: FontStyles.Bold, padH: 10, padV: 3);
        NativeUguiFactory.SetLayout(btnClose.Root, minW: 94f, prefW: 102f, minH: 30f);

        // 筛选行：品质芯片 + 中文搜索框
        var filterRow = _ui.CreateHorizontalRow("FilterRow", winGo.transform, spacing: 5f);
        NativeUguiFactory.SetLayout(filterRow, flexW: 1f, minH: 30f, prefH: 30f);

        _skillOverviewFilterBtns.Clear();
        (string Key, string Label)[] filterDefs =
        {
            ("All", "全部"),
            ("Overflow", "溢出收纳"),
            ("Legendary", "传奇"),
            ("Diamond", "钻石"),
            ("Gold", "黄金"),
            ("Silver", "白银"),
            ("Bronze", "青铜"),
        };
        for (int i = 0; i < filterDefs.Length; i++)
        {
            var fd = filterDefs[i];
            var fb = _ui.CreateButton("SkillFilter_" + fd.Key, filterRow.transform, fd.Label, 12f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    _skillOverviewTierFilter = fd.Key;
                    _skillOverviewPage = 0;
                    RenderSkillOverviewList();
                }, borderColor: NativeUguiFactory.ColGoldDim, padH: 8, padV: 3);
            NativeUguiFactory.SetLayout(fb.Root, minW: fd.Key == "Overflow" ? 80f : 56f, prefW: fd.Key == "Overflow" ? 86f : 60f, minH: 28f);
            _skillOverviewFilterBtns.Add((fd.Key, fd.Label, fb));
        }

        _skillOverviewSearchInput = _ui.CreateInputField("SkillOverviewSearch", filterRow.transform, "输入中文技能名或效果关键词检索...", "", 13f, 32);
        NativeUguiFactory.SetLayout(_skillOverviewSearchInput.gameObject, minW: 200f, flexW: 1f, minH: 28f);
        _skillOverviewSearchInput.onValueChanged.AddListener(val =>
        {
            _skillOverviewSearch = val ?? string.Empty;
            _skillOverviewPage = 0;
            RenderSkillOverviewList();
        });

        // 中部滚动区
        _skillOverviewScroll = _ui.CreateScrollView("SkillOverviewScroll", winGo.transform);
        NativeUguiFactory.SetLayout(_skillOverviewScroll.Root, flexW: 1f, minH: 420f, flexH: 1f);
        var scrollVlg = _skillOverviewScroll.Content.GetComponent<VerticalLayoutGroup>();
        if (scrollVlg != null)
        {
            scrollVlg.spacing = 7f;
            scrollVlg.padding = new RectOffset(4, 6, 4, 10);
        }

        // 底部分页栏
        _skillOverviewPagerRow = _ui.CreateHorizontalRow("PagerRow", winGo.transform, spacing: 8f);
        NativeUguiFactory.SetLayout(_skillOverviewPagerRow, flexW: 1f, minH: 30f, prefH: 30f);

        var tipTxt = _ui.CreateText("PagerTip", _skillOverviewPagerRow.transform,
            $"盘面保持前 {SkillBoardVisibleCap} 个清晰原寸，全部技能均可在此翻阅（按 ESC 或点背景关闭）",
            11.8f, NativeUguiFactory.ColMuted, wrap: false);
        NativeUguiFactory.SetLayout(tipTxt.gameObject, flexW: 1f, minH: 26f);

        _skillOverviewPrevBtn = _ui.CreateButton("BtnSkillPrevPage", _skillOverviewPagerRow.transform, "上一页", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                if (_skillOverviewPage > 0)
                {
                    _skillOverviewPage--;
                    RenderSkillOverviewList();
                }
            }, borderColor: NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(_skillOverviewPrevBtn.Root, minW: 70f, prefW: 74f, minH: 28f);

        _skillOverviewPageText = _ui.CreateText("PageText", _skillOverviewPagerRow.transform, "第 1 / 1 页", 12.2f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.Center, wrap: false);
        NativeUguiFactory.SetLayout(_skillOverviewPageText.gameObject, minW: 130f, prefW: 150f, minH: 28f);

        _skillOverviewNextBtn = _ui.CreateButton("BtnSkillNextPage", _skillOverviewPagerRow.transform, "下一页", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                _skillOverviewPage++;
                RenderSkillOverviewList();
            }, borderColor: NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(_skillOverviewNextBtn.Root, minW: 70f, prefW: 74f, minH: 28f);

        _skillOverviewRoot.SetActive(false);
        _skillOverviewCanvas.enabled = false;
        if (_skillOverviewRaycaster != null) _skillOverviewRaycaster.enabled = false;
    }

    internal void OpenSkillOverviewPanel()
    {
        EnsureSkillOverviewBuilt();
        if (_skillOverviewRoot == null) return;

        // 按安全区动态适配弹窗尺寸，确保高分/小窗均不越界
        float safeW = ResolveSafeViewportCanvasWidth();
        float safeH = ResolveSafeViewportCanvasHeight();
        if (_skillOverviewWindowRt != null)
        {
            _skillOverviewWindowRt.sizeDelta = new Vector2(
                Mathf.Clamp(safeW - 80f, 760f, 1080f),
                Mathf.Clamp(safeH - 96f, 520f, 740f));
        }

        _skillOverviewOpen = true;
        _skillOverviewTierFilter = "All";
        _skillOverviewSearch = string.Empty;
        _skillOverviewPage = 0;
        _skillOverviewSearchInput?.SetTextWithoutNotify(string.Empty);

        _skillOverviewCanvas.enabled = true;
        if (_skillOverviewRaycaster != null) _skillOverviewRaycaster.enabled = true;
        _skillOverviewRoot.SetActive(true);
        if (_skillOverflowEntryBtn?.Root != null) _skillOverflowEntryBtn.Root.SetActive(false);

        RefreshSkillOverviewSnapshotAndRender(resetPage: true);
    }

    internal void CloseSkillOverviewPanel()
    {
        if (!_skillOverviewOpen && (_skillOverviewRoot == null || !_skillOverviewRoot.activeSelf)) return;
        _skillOverviewOpen = false;
        if (_skillOverviewRoot != null) _skillOverviewRoot.SetActive(false);
        if (_skillOverviewCanvas != null) _skillOverviewCanvas.enabled = false;
        if (_skillOverviewRaycaster != null) _skillOverviewRaycaster.enabled = false;
        _lastSkillOverflowKey = string.Empty;
        MarkHudDirty();
    }

    private void RefreshSkillOverviewSnapshotAndRender(bool resetPage)
    {
        _skillOverviewSnapshot = CollectCurrentPlayerSkillsSnapshot();
        if (resetPage) _skillOverviewPage = 0;
        RenderSkillOverviewList();
    }

    private void RenderSkillOverviewList()
    {
        if (!_skillOverviewBuilt || _skillOverviewScroll?.Content == null) return;

        int total = _skillOverviewSnapshot.Count;
        var badgeState = ComputeSkillOverflowBadgeState(total);
        if (_skillOverviewSummaryText != null)
        {
            _skillOverviewSummaryText.text = badgeState.OverflowCount > 0
                ? $"共 {total} 个技能 · 盘面清晰展示前 {SkillBoardVisibleCap} 个 · 已收纳 +{badgeState.OverflowCount} 个"
                : $"共 {total} 个技能（均在盘面展示）";
        }

        // 更新筛选按钮显隐与高亮（「溢出收纳」仅存在溢出时显示）
        for (int i = 0; i < _skillOverviewFilterBtns.Count; i++)
        {
            var fb = _skillOverviewFilterBtns[i];
            if (fb.Btn?.Root == null) continue;
            bool visible = !string.Equals(fb.FilterKey, "Overflow", StringComparison.Ordinal) || badgeState.OverflowCount > 0;
            fb.Btn.Root.SetActive(visible);
            if (!visible && string.Equals(_skillOverviewTierFilter, "Overflow", StringComparison.Ordinal))
            {
                _skillOverviewTierFilter = "All";
            }
            bool active = string.Equals(_skillOverviewTierFilter, fb.FilterKey, StringComparison.OrdinalIgnoreCase);
            StyleSelectableChip(fb.Btn, active);
            if (string.Equals(fb.FilterKey, "Overflow", StringComparison.Ordinal) && badgeState.OverflowCount > 0)
            {
                fb.Btn.Label.text = $"溢出 (+{badgeState.OverflowCount})";
            }
        }

        var filtered = FilterAndSortSkillOverviewItems(_skillOverviewSnapshot, _skillOverviewTierFilter, _skillOverviewSearch);
        var (clampedPage, totalPages, startIdx, sliceCount) = ComputeSkillOverviewPageSlice(filtered.Count, _skillOverviewPage, SkillOverviewPageSize);
        _skillOverviewPage = clampedPage;

        ClearChildren(_skillOverviewScroll.Content);

        if (filtered.Count == 0)
        {
            string emptyMsg = total == 0
                ? "当前尚未获得技能，获得技能后会显示在这里。"
                : "当前筛选条件下没有匹配的技能，可清空搜索词或切换「全部」。";
            _ui.CreateText("EmptySkills", _skillOverviewScroll.Content, emptyMsg, 13.5f, NativeUguiFactory.ColMuted, align: TextAlignmentOptions.Center, wrap: true);
        }
        else
        {
            GameObject curRow = null;
            for (int i = 0; i < sliceCount; i++)
            {
                if (i % 2 == 0)
                {
                    curRow = _ui.CreateHorizontalRow("SkillGridRow_" + (i / 2), _skillOverviewScroll.Content, spacing: 8f);
                    var hlg = curRow.GetComponent<HorizontalLayoutGroup>();
                    if (hlg != null) hlg.childAlignment = TextAnchor.UpperLeft;
                }
                var item = filtered[startIdx + i];
                BuildSkillOverviewItemCard(curRow.transform, item);
            }
            if (sliceCount % 2 == 1 && curRow != null)
            {
                var spacer = new GameObject("SkillCardSpacer", typeof(RectTransform));
                spacer.transform.SetParent(curRow.transform, worldPositionStays: false);
                NativeUguiFactory.SetLayout(spacer, minW: 320f, flexW: 1f, minH: 76f);
            }
        }

        bool hasMultiPage = totalPages > 1;
        if (_skillOverviewPrevBtn?.Button != null)
        {
            _skillOverviewPrevBtn.Root.SetActive(hasMultiPage);
            _skillOverviewPrevBtn.Button.interactable = clampedPage > 0;
        }
        if (_skillOverviewNextBtn?.Button != null)
        {
            _skillOverviewNextBtn.Root.SetActive(hasMultiPage);
            _skillOverviewNextBtn.Button.interactable = clampedPage + 1 < totalPages;
        }
        if (_skillOverviewPageText != null)
        {
            _skillOverviewPageText.gameObject.SetActive(hasMultiPage || filtered.Count > 0);
            _skillOverviewPageText.text = filtered.Count == 0
                ? "0 项"
                : (hasMultiPage
                    ? $"第 {clampedPage + 1} / {totalPages} 页（共 {filtered.Count} 个）"
                    : $"共 {filtered.Count} 个");
        }

        Canvas.ForceUpdateCanvases();
        LayoutRebuilder.ForceRebuildLayoutImmediate(_skillOverviewScroll.Content);
        if (_skillOverviewScroll.ScrollRect != null)
        {
            _skillOverviewScroll.ScrollRect.verticalNormalizedPosition = 1f;
        }
    }

    private void BuildSkillOverviewItemCard(Transform rowParent, SkillOverviewItemModel item)
    {
        Color tierBorder = GetSkillTierBorderColor(item.TierKey);
        var card = _ui.CreateCard("SkillItem_" + item.BoardOrder, rowParent, NativeUguiFactory.ColSubCardBg, tierBorder, padH: 9, padV: 7, spacing: 4f);
        NativeUguiFactory.SetLayout(card, minW: 320f, flexW: 1f, minH: 76f);

        var bodyRow = _ui.CreateHorizontalRow("Body", card.transform, spacing: 9f);
        var bodyHlg = bodyRow.GetComponent<HorizontalLayoutGroup>();
        if (bodyHlg != null) bodyHlg.childAlignment = TextAnchor.UpperLeft;

        // 左侧 48x48 技能图标框
        var iconFrame = new GameObject("IconFrame", typeof(RectTransform), typeof(Image));
        iconFrame.transform.SetParent(bodyRow.transform, worldPositionStays: false);
        NativeUguiFactory.SetLayout(iconFrame, minW: 48f, prefW: 48f, minH: 48f, prefH: 48f);
        var frameImg = iconFrame.GetComponent<Image>();
        frameImg.color = new Color(tierBorder.r * 0.35f, tierBorder.g * 0.35f, tierBorder.b * 0.35f, 0.95f);
        var frameOutline = iconFrame.AddComponent<Outline>();
        frameOutline.effectColor = tierBorder;
        frameOutline.effectDistance = new Vector2(1.4f, -1.4f);

        if (item.IconTexture != null)
        {
            var rawGo = new GameObject("IconTex", typeof(RectTransform), typeof(RawImage));
            rawGo.transform.SetParent(iconFrame.transform, worldPositionStays: false);
            var rawRt = (RectTransform)rawGo.transform;
            rawRt.anchorMin = Vector2.zero;
            rawRt.anchorMax = Vector2.one;
            rawRt.offsetMin = new Vector2(2f, 2f);
            rawRt.offsetMax = new Vector2(-2f, -2f);
            var rawImg = rawGo.GetComponent<RawImage>();
            rawImg.texture = item.IconTexture;
            rawImg.raycastTarget = false;
        }
        else
        {
            string mono = !string.IsNullOrEmpty(item.TitleZh) ? item.TitleZh.Substring(0, 1) : "技";
            var fallbackTxt = _ui.CreateText("FallbackMono", iconFrame.transform, mono, 20f, tierBorder, FontStyles.Bold, TextAlignmentOptions.Center, wrap: false);
            var fRt = (RectTransform)fallbackTxt.transform;
            fRt.anchorMin = Vector2.zero;
            fRt.anchorMax = Vector2.one;
            fRt.offsetMin = Vector2.zero;
            fRt.offsetMax = Vector2.zero;
        }

        // 右侧文本列：标题 + 品质/收纳徽章 + 效果正文
        var textCol = _ui.CreateVerticalGroup("TextCol", bodyRow.transform, spacing: 3f);
        NativeUguiFactory.SetLayout(textCol, flexW: 1f, minH: 48f);

        string tierZh = TranslateTierZh(item.TierKey);
        string tierHex = GetSkillTierBadgeHex(item.TierKey);
        var titleSb = new StringBuilder(96);
        titleSb.Append("<b>").Append(item.TitleZh).Append("</b>");
        titleSb.Append("  <size=11><color=").Append(tierHex).Append(">[").Append(tierZh).Append("]</color></size>");
        if (item.IsHextech)
        {
            titleSb.Append(" <size=11><color=#E879F9>[海克斯]</color></size>");
        }
        if (item.IsOverflowSlot)
        {
            titleSb.Append(" <size=11><color=#FCD34D>[收纳]</color></size>");
        }

        _ui.CreateText("SkillName", textCol.transform, titleSb.ToString(), 13.5f, NativeUguiFactory.ColCream, wrap: true);
        _ui.CreateText("SkillDesc", textCol.transform, item.DescriptionZh, 11.8f, new Color(0.84f, 0.81f, 0.76f, 1f), wrap: true);
    }
}
