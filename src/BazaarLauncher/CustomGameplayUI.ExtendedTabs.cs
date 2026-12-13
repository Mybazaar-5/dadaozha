using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BazaarLauncher.Core;
using BazaarLauncher.Modules;
using BazaarModSdk;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher;

/// <summary>
/// CustomGameplayUI 三大扩展页签与原生 Toast/模式直达同步实现（Phase 2 扁平 4 栏 100% 同构）：
///   - 一级 Tab 2「沙盒发卡」：一键 999 金/满血/全解锁、自镜像模拟对战、盘面存对手方案、中文筛选发卡/发技能与自定义 Mod 卡快发；
///   - 一级 Tab 3「Mod」：单局勾选 + 运行时启停 + 二次确认快捷删除卸载（DELETE /api/workshop/mods/{modId}），无已装 Mod 单行折叠指引；
///   - 一级 Tab 4「社交」：公开房/密码房、实时聊天与播报（SSE）、观战回放、8 大排行榜，以及原版设置与一键诊断上报快捷条。
/// </summary>
internal sealed partial class CustomGameplayUI
{
    // ── 扩展页签按钮与根容器（扁平 4 栏：模式玩法 / 沙盒发卡 / Mod / 社交） ───────
    private NativeUguiFactory.ButtonHandle _tabSandboxBtn;
    private NativeUguiFactory.ButtonHandle _tabWorkshopBtn;
    private NativeUguiFactory.ButtonHandle _tabSocialBtn;

    private GameObject _sandboxTabRoot;
    private GameObject _workshopTabRoot;
    private GameObject _socialTabRoot;

    // ── 原生轻提示 Toast 横幅 ──────────────────────────────────────────────────
    private GameObject _toastGo;
    private Image _toastBg;
    private TextMeshProUGUI _toastText;
    private float _toastExpireAt;

    // ── 一级 Tab 2：沙盒发卡控件引用 ──────────────────────────────────────────
    private TextMeshProUGUI _sandboxStatusBannerText;
    private TMP_InputField _sandboxCardIdInput;
    private TMP_InputField _sandboxSearchInput;
    private TMP_InputField _sandboxGoldInput;
    private TMP_InputField _sandboxHpInput;
    private TextMeshProUGUI _sandboxResultText;
    private bool _sandboxGrantSkillMode;
    private int _sandboxTierIdx = 2; // 默认 Gold（黄金）
    private bool _sandboxToStash;
    private NativeUguiFactory.ButtonHandle _sandboxModeItemsBtn;
    private NativeUguiFactory.ButtonHandle _sandboxModeSkillsBtn;
    private readonly NativeUguiFactory.ButtonHandle[] _sandboxTierButtons = new NativeUguiFactory.ButtonHandle[Tiers.Length];
    private NativeUguiFactory.ButtonHandle _sandboxSectionHandBtn;
    private NativeUguiFactory.ButtonHandle _sandboxSectionStashBtn;
    private Transform _sandboxSearchMatchesContainer;
    private Transform _sandboxModQuickListContainer;

    // ── 一级 Tab 3：Mod 中心控件引用 ──────────────────────────────────────────
    private TextMeshProUGUI _workshopSyncSummaryText;
    private NativeUguiFactory.ToggleHandle _modAcceptServerToggle;
    private Transform _serverModsListContainer;
    private GameObject _modAdvancedFoldGo;
    private NativeUguiFactory.ButtonHandle _modAdvancedFoldBtn;
    private bool _modAdvancedFoldExpanded;
    private Transform _externalModTabsContainer;
    private string _modPendingDeleteId = string.Empty;
    private float _modPendingDeleteUntil;

    // ── 一级 Tab 4：多人社交与观战控件引用 ──────────────────────────────────────
    private TMP_InputField _socialRoomNameInput;
    private TMP_InputField _socialRoomPwdInput;
    private TMP_InputField _socialJoinCodeInput;
    private TMP_InputField _socialJoinPwdInput;
    private Transform _socialLobbiesContainer;
    private Transform _socialChatMessagesContainer;
    private TMP_InputField _socialChatInput;
    private Transform _socialSpectateContainer;
    private Transform _socialReplaysContainer;
    private Transform _socialLeaderboardContainer;
    private readonly List<(string Key, NativeUguiFactory.ButtonHandle Btn)> _leaderboardTabButtons = new();
    private string _activeLeaderboardKey = "endless";
    private string _activeChatChannel = "lobby";
    private sealed class SocialSseHandle
    {
        public CancellationTokenSource Cts { get; }
        private int _disposed;

        public SocialSseHandle(CancellationTokenSource cts)
        {
            Cts = cts ?? throw new ArgumentNullException(nameof(cts));
        }

        public bool IsCancellationRequested
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0) return true;
                try { return Cts.IsCancellationRequested; }
                catch (ObjectDisposedException) { return true; }
            }
        }

        public void CancelAndDisposeOnce()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Cts.Cancel(); } catch { }
            try { Cts.Dispose(); } catch { }
        }
    }

    private SocialSseHandle _socialSseHandle;
    private string _subscribedSseKey = string.Empty;
    private long _lastSocialEventId;
    private readonly List<(long Id, string Channel, string Sender, string Content)> _socialMessages = new();

    // ── 对外导航与主大厅模式直达同步接口 ──────────────────────────────────────

    internal void OpenPanelOnTab(UiTab tab)
    {
        if (tab == UiTab.Performance)
        {
            OpenNativeGameSettings();
            ShowToastBanner("设置已归入原版「ESC → 设置 → 大盗扎」", isError: false, seconds: 3.2f);
            return;
        }
        EnsureModalBuilt();
        _activeTab = tab;
        OpenPanel();
        SwitchTab(tab);
    }

    internal void InvokeExternalCustomPopupBuilder(Action<object> buildContent)
    {
        if (buildContent == null || _externalModTabsContainer == null) return;
        try
        {
            ClearChildren(_externalModTabsContainer);
            buildContent(_externalModTabsContainer as RectTransform);
        }
        catch (Exception ex)
        {
            SetStatus("第三方 Mod 界面构建异常：" + ex.Message, isError: true);
        }
    }

    internal void ShowToastBanner(string message, bool isError = false, float seconds = 3.6f)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        EnsureHudBuilt();
        if (_toastGo == null && _safeViewportRoot != null)
        {
            BuildToastBanner(_safeViewportRoot);
        }
        if (_toastGo == null) return;

        _toastBg.color = isError ? new Color(0.42f, 0.10f, 0.12f, 0.94f) : new Color(0.08f, 0.22f, 0.16f, 0.94f);
        _toastText.color = isError ? NativeUguiFactory.ColErrorText : NativeUguiFactory.ColGold;
        _toastText.text = message;
        _toastGo.SetActive(true);
        _toastExpireAt = Time.unscaledTime + Mathf.Clamp(seconds, 1f, 15f);
        if (_hudCanvas != null) _hudCanvas.enabled = true;
    }

    private void TickToastBanner(float now)
    {
        if (_toastGo != null && _toastGo.activeSelf && now >= _toastExpireAt)
        {
            _toastGo.SetActive(false);
            MarkHudDirty();
        }
    }

    private void BuildToastBanner(Transform parent)
    {
        _toastGo = _ui.CreateBox("BazaarToastBanner", parent, new Color(0.08f, 0.22f, 0.16f, 0.94f), rounded: true, raycastTarget: false);
        var rt = _toastGo.GetComponent<RectTransform>();
        rt.anchorMin = new Vector2(0.5f, 1f);
        rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(0f, -66f);
        rt.sizeDelta = new Vector2(600f, 34f);

        // P1-49：附加独立排序子 Canvas（sortingOrder=560 > _modalCanvas=500，无 GraphicRaycaster），确保弹窗打开时 Toast 仍清晰可见且不阻挡点击
        var toastCanvas = _toastGo.AddComponent<Canvas>();
        toastCanvas.overrideSorting = true;
        toastCanvas.sortingOrder = 560;

        _toastBg = _toastGo.GetComponent<Image>();
        _toastText = _ui.CreateText("ToastText", _toastGo.transform, string.Empty, 14f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.Center, wrap: false);
        NativeUguiFactory.StretchFill(_toastText.rectTransform);
        _toastText.rectTransform.offsetMin = new Vector2(12f, 4f);
        _toastText.rectTransform.offsetMax = new Vector2(-12f, -4f);
        _toastGo.SetActive(false);
    }

    /// <summary>
    /// 响应主大厅 7 大模式与预设原生直达选择，同步服务端 /custom-rules/me/mode/{id} 或 /preset/{id} 并回退 /custom-rules/me。
    /// </summary>
    internal void ApplyQuickModeFromNativeLobby(string quickId, string modeId, string presetId, string titleZh)
    {
        _normalRules.EnsureCollections();
        _normalRules.ApplyLocalPresetDefaults(presetId, modeId);
        _normalBuf.SyncFromRules(_normalRules);

        // D4-P1-4：进入 Task.Run 前在主线程先深拷贝不可变规则快照，禁止后台直接访问可变 _normalRules
        var rulesSnapshot = _normalRules.Clone();
        _rulesVersion++;
        MarkHudDirty();
        SetStatus($"正在同步下局玩法模式「{titleZh}」...", isError: false);
        ShowToastBanner($"正在切换下局玩法：【{titleZh}】...");

        _ = Task.Run(async () =>
        {
            NameAuth.HttpJsonResponse resp;
            if (!string.Equals(modeId, "Standard", StringComparison.OrdinalIgnoreCase))
            {
                resp = await NameAuth.PostJsonAsync($"/custom-rules/me/mode/{Uri.EscapeDataString(modeId)}", new { presetId, modeId }).ConfigureAwait(false);
            }
            else
            {
                resp = await NameAuth.PostJsonAsync($"/custom-rules/me/preset/{Uri.EscapeDataString(presetId)}", new { presetId, modeId }).ConfigureAwait(false);
            }

            // 向后兼容旧服务端：若快捷端点不存在则回退 PUT /custom-rules/me（使用主线程不可变快照）
            if (!resp.Ok && (resp.StatusCode == 404 || resp.StatusCode == 405))
            {
                resp = await NameAuth.PutJsonAsync("/custom-rules/me", rulesSnapshot).ConfigureAwait(false);
            }

            string serverNoticeZh = null;
            if (resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
            {
                try
                {
                    var jo = JObject.Parse(resp.Body);
                    serverNoticeZh = (string)(jo["noticeZh"] ?? jo["warningZh"] ?? jo["messageZh"]);
                }
                catch { }
            }

            _pendingUpdates.Enqueue(() =>
            {
                if (resp.Ok)
                {
                    var srv = TryDeserializeRules(resp.Body);
                    if (srv != null)
                    {
                        _normalDirty = false;
                        _normalRules = srv;
                        _normalRules.NormalizeBounds();
                        _normalBuf.SyncFromRules(_normalRules);
                    }
                    string noticeSuffix = string.IsNullOrWhiteSpace(serverNoticeZh) ? string.Empty : $"（{Truncate(serverNoticeZh.Trim(), 42)}）";
                    SetStatus($"已切换下局玩法「{titleZh}」并同步服务端（下局生效）{noticeSuffix}", isError: false);
                    ShowToastBanner($"已切换下局玩法：【{titleZh}】（下局生效）{noticeSuffix}");
                }
                else
                {
                    SetStatus($"模式「{titleZh}」本地已切，服务端同步提示：{Truncate(resp.Error, 52)}", isError: true);
                    ShowToastBanner($"服务端同步提示：{Truncate(resp.Error, 48)}", isError: true);
                }

                NativeMenuEmbedModule.Instance?.SyncSelectedQuickModeFromRules(_normalRules.SpecialModeId, _normalRules.PresetId);
                BazaarLauncherPlugin.Host?.EventBus.Publish(
                    new ActiveRulesUpdatedModEvent(_rulesVersion, _normalRules.SpecialModeId, _normalRules.PresetId, false));
                MarkHudDirty();
                if (_isOpen) RefreshModalContentsIfOpen();
            });
        });
    }

    // ── 构建三大扩展页签（由 EnsureModalBuilt 调用） ─────────────────────────

    private void BuildExtendedTabs(Transform contentRoot)
    {
        BuildSandboxGrantTab(contentRoot);
        BuildWorkshopAndModCenterTab(contentRoot);
        BuildSocialAndSpectateTab(contentRoot);
    }

    private void UpdateExtendedTabsVisibility()
    {
        if (_sandboxTabRoot != null) _sandboxTabRoot.SetActive(_activeTab == UiTab.Sandbox);
        if (_workshopTabRoot != null) _workshopTabRoot.SetActive(_activeTab == UiTab.Workshop);
        if (_socialTabRoot != null) _socialTabRoot.SetActive(_activeTab == UiTab.Social);

        if (_tabSandboxBtn != null) StyleTab(_tabSandboxBtn, _activeTab == UiTab.Sandbox);
        if (_tabWorkshopBtn != null) StyleTab(_tabWorkshopBtn, _activeTab == UiTab.Workshop);
        if (_tabSocialBtn != null) StyleTab(_tabSocialBtn, _activeTab == UiTab.Social);

        if (_activeTab == UiTab.Sandbox) RefreshSandboxTabUi();
        else if (_activeTab == UiTab.Workshop) RefreshWorkshopTabUi();
        else if (_activeTab == UiTab.Social) RefreshSocialTabData();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 一级 Tab 2：沙盒发卡（一键 999 金/满血/模拟对战 + 中文筛选发卡/发技能）
    // ═════════════════════════════════════════════════════════════════════════

    private void BuildSandboxGrantTab(Transform parent)
    {
        _sandboxTabRoot = _ui.CreateVerticalGroup("SandboxTabRoot", parent, spacing: 10f);

        // 1. 顶部快捷操作卡：一键 999 金/满血/全解锁 + 自镜像模拟对战 + 盘面存方案
        var quickCard = _ui.CreateCard("SandboxQuickCard", _sandboxTabRoot.transform, NativeUguiFactory.ColAmberBg, NativeUguiFactory.ColGold, padH: 14, padV: 10, spacing: 8f);
        var hdrRow = _ui.CreateHorizontalRow("Header", quickCard.transform, spacing: 8f);
        var title = _ui.CreateText("Title", hdrRow.transform, "沙盒发卡与测试台（仅沙盒实验室对局激活 · 不污染榜单/镜像）", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(title.gameObject, flexW: 1f, minH: 26f);

        var btnSwitchSandbox = _ui.CreateButton("BtnQuickSwitchSandbox", hdrRow.transform, "下局切为沙盒模式", 12.5f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
            {
                ApplyQuickModeFromNativeLobby("sandbox", "SandboxLab", "PureOfficial", "沙盒实验室");
            }, NativeUguiFactory.ColGoldDim, FontStyles.Bold, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnSwitchSandbox.Root, minW: 132f, prefW: 142f, minH: 28f);

        _sandboxStatusBannerText = _ui.CreateText("SandboxStatusBanner", quickCard.transform,
            "提示：请切换至「沙盒实验室」模式进入对局，即可实时发卡、发技能、满金满血与自镜像模拟对战。", 12.5f, NativeUguiFactory.ColCream, wrap: true);

        var presetActRow = _ui.CreateHorizontalRow("SandboxOneClickRow", quickCard.transform, spacing: 8f);
        var btnOneClickRich = _ui.CreateButton("BtnOneClick999", presetActRow.transform, "一键 999 金 + 2000 满血 + 全解锁槽", 13.5f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
            {
                if (_sandboxGoldInput != null) _sandboxGoldInput.SetTextWithoutNotify("999");
                if (_sandboxHpInput != null) _sandboxHpInput.SetTextWithoutNotify("2000");
                SendSandboxApi("/api/sandbox/set-stats", new { gold = 999, healthMax = 2000, prestige = 99, unlockAllSlots = true }, "一键 999 金 + 满血 + 全解锁已生效");
            }, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(btnOneClickRich.Root, minW: 250f, flexW: 1f, minH: 34f);

        var btnMirrorTest = _ui.CreateButton("BtnSandboxMirror", presetActRow.transform, "自镜像模拟对战", 13.5f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
            {
                SendSandboxApi("/api/sandbox/test-combat", new { opponentSource = "self_mirror" }, "沙盒自镜像战斗推演完成");
            }, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(btnMirrorTest.Root, minW: 144f, prefW: 158f, minH: 34f);

        var btnToLineup = _ui.CreateButton("BtnSandboxToLineup", presetActRow.transform, "存为对手方案", 13f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, SpOpenCaptureSandboxPopup, NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(btnToLineup.Root, minW: 118f, prefW: 128f, minH: 34f);

        var customStatRow = _ui.CreateHorizontalRow("SandboxCustomStatsRow", quickCard.transform, spacing: 6f);
        var gLbl = _ui.CreateText("GLbl", customStatRow.transform, "自定义金币：", 12.5f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(gLbl.gameObject, minW: 78f, prefW: 82f, minH: 28f);
        _sandboxGoldInput = _ui.CreateInputField("SandboxGold", customStatRow.transform, "金币", "999", fontSize: 13f, charLimit: 7, contentType: TMP_InputField.ContentType.IntegerNumber);
        NativeUguiFactory.SetLayout(_sandboxGoldInput.gameObject, minW: 90f, prefW: 100f, minH: 28f, prefH: 28f);
        var hLbl = _ui.CreateText("HLbl", customStatRow.transform, "最大生命：", 12.5f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(hLbl.gameObject, minW: 70f, prefW: 74f, minH: 28f);
        _sandboxHpInput = _ui.CreateInputField("SandboxHp", customStatRow.transform, "最大生命", "2000", fontSize: 13f, charLimit: 7, contentType: TMP_InputField.ContentType.IntegerNumber);
        NativeUguiFactory.SetLayout(_sandboxHpInput.gameObject, minW: 96f, prefW: 106f, minH: 28f, prefH: 28f);
        var btnApplyStats = _ui.CreateButton("BtnSandboxStats", customStatRow.transform, "应用自定义数值", 12.5f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                int gold = int.TryParse(_sandboxGoldInput?.text, out int g) ? g : 999;
                int hp = int.TryParse(_sandboxHpInput?.text, out int h) ? h : 2000;
                SendSandboxApi("/api/sandbox/set-stats", new { gold, healthMax = hp, prestige = 99, unlockAllSlots = true }, "沙盒数值已生效");
            }, NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(btnApplyStats.Root, minW: 126f, prefW: 138f, minH: 28f);

        _sandboxResultText = _ui.CreateText("SandboxResult", quickCard.transform, "操作结果将在此显示。", 12.5f, NativeUguiFactory.ColEmeraldText, wrap: true);

        // 2. 中文筛选发卡 / 发技能主卡
        var grantCard = _ui.CreateCard("SandboxGrantFilterCard", _sandboxTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 8f);
        _ui.CreateText("Title", grantCard.transform, "中文筛选发卡 / 发技能（点击即发，支持中文名与模板 ID 模糊搜索）", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);

        var filterCtrlRow = _ui.CreateHorizontalRow("FilterCtrlRow", grantCard.transform, spacing: 6f);
        _sandboxModeItemsBtn = _ui.CreateButton("BtnSbItems", filterCtrlRow.transform, "发物品", 12.5f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
            {
                _sandboxGrantSkillMode = false;
                RefreshSandboxControlsVisual();
                RebuildSandboxSearchMatches();
            }, NativeUguiFactory.ColGold, FontStyles.Bold, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(_sandboxModeItemsBtn.Root, minW: 74f, prefW: 80f, minH: 28f);

        _sandboxModeSkillsBtn = _ui.CreateButton("BtnSbSkills", filterCtrlRow.transform, "发技能", 12.5f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                _sandboxGrantSkillMode = true;
                RefreshSandboxControlsVisual();
                RebuildSandboxSearchMatches();
            }, NativeUguiFactory.ColGoldDim, FontStyles.Bold, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(_sandboxModeSkillsBtn.Root, minW: 74f, prefW: 80f, minH: 28f);

        var tLbl = _ui.CreateText("TierLbl", filterCtrlRow.transform, "品质：", 12.5f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(tLbl.gameObject, minW: 44f, prefW: 46f, minH: 28f);
        for (int t = 0; t < Tiers.Length; t++)
        {
            int tierIdx = t;
            var tb = _ui.CreateButton("SbTier_" + Tiers[t], filterCtrlRow.transform, TranslateTierZh(Tiers[t]), 12f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    _sandboxTierIdx = tierIdx;
                    RefreshSandboxControlsVisual();
                }, NativeUguiFactory.ColGoldDim, padH: 5, padV: 2);
            NativeUguiFactory.SetLayout(tb.Root, minW: 54f, prefW: 60f, minH: 28f);
            _sandboxTierButtons[t] = tb;
        }

        _sandboxSectionHandBtn = _ui.CreateButton("BtnSbHand", filterCtrlRow.transform, "到手牌", 12f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
            {
                _sandboxToStash = false;
                RefreshSandboxControlsVisual();
            }, NativeUguiFactory.ColGold, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(_sandboxSectionHandBtn.Root, minW: 64f, prefW: 68f, minH: 28f);

        _sandboxSectionStashBtn = _ui.CreateButton("BtnSbStash", filterCtrlRow.transform, "到背包", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                _sandboxToStash = true;
                RefreshSandboxControlsVisual();
            }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
        NativeUguiFactory.SetLayout(_sandboxSectionStashBtn.Root, minW: 64f, prefW: 68f, minH: 28f);

        var searchRow = _ui.CreateHorizontalRow("SandboxSearchRow", grantCard.transform, spacing: 8f);
        _sandboxSearchInput = _ui.CreateInputField("SandboxSearchInput", searchRow.transform, "输入中文名 / 英雄名 / 模板 ID 筛选...", "", fontSize: 13.5f, charLimit: 64);
        NativeUguiFactory.SetLayout(_sandboxSearchInput.gameObject, minW: 260f, flexW: 1f, minH: 30f, prefH: 30f);
        _sandboxSearchInput.onValueChanged.AddListener(_ => RebuildSandboxSearchMatches());

        var directRow = _ui.CreateHorizontalRow("SandboxDirectRow", grantCard.transform, spacing: 8f);
        _sandboxCardIdInput = _ui.CreateInputField("SandboxCardId", directRow.transform, "直接输入精确 ID、短 ID 或中文名发放...", "", fontSize: 13f, charLimit: 80);
        NativeUguiFactory.SetLayout(_sandboxCardIdInput.gameObject, minW: 240f, flexW: 1f, minH: 28f, prefH: 28f);
        var btnGrantDirect = _ui.CreateButton("BtnGrantCard", directRow.transform, "按当前品质直发", 12.5f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
            {
                string cid = _sandboxCardIdInput?.text?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(cid))
                {
                    SetStatus("请先输入要发放的卡牌 ID、短 ID 或中文名", true);
                    ShowToastBanner("请先输入要发放的卡牌 ID、短 ID 或中文名", isError: true);
                    return;
                }
                string tier = Tiers[Math.Clamp(_sandboxTierIdx, 0, Tiers.Length - 1)];
                string sec = _sandboxGrantSkillMode ? "Skill" : (_sandboxToStash ? "Stash" : "Hand");
                SendSandboxApi("/api/sandbox/grant-card", new { templateId = cid, tier, section = sec }, $"已发放 {cid}");
            }, NativeUguiFactory.ColGold);
        NativeUguiFactory.SetLayout(btnGrantDirect.Root, minW: 132f, prefW: 144f, minH: 28f);

        _sandboxSearchMatchesContainer = _ui.CreateVerticalGroup("SandboxMatchesList", grantCard.transform, spacing: 4f).transform;

        // 3. 已安装 Mod 自定义卡牌/技能快捷发放区
        var modQuickCard = _ui.CreateCard("SandboxModQuickCard", _sandboxTabRoot.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        _ui.CreateText("Title", modQuickCard.transform, "自定义 Mod 卡牌 / 技能快捷发放", 14.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _sandboxModQuickListContainer = _ui.CreateVerticalGroup("SandboxModQuickList", modQuickCard.transform, spacing: 4f).transform;

        _sandboxTabRoot.SetActive(false);
    }

    private void RefreshSandboxControlsVisual()
    {
        StyleSelectableChip(_sandboxModeItemsBtn, !_sandboxGrantSkillMode);
        StyleSelectableChip(_sandboxModeSkillsBtn, _sandboxGrantSkillMode);
        for (int t = 0; t < _sandboxTierButtons.Length; t++)
        {
            StyleSelectableChip(_sandboxTierButtons[t], t == _sandboxTierIdx);
        }
        if (_sandboxSectionHandBtn?.Root != null) _sandboxSectionHandBtn.Root.SetActive(!_sandboxGrantSkillMode);
        if (_sandboxSectionStashBtn?.Root != null) _sandboxSectionStashBtn.Root.SetActive(!_sandboxGrantSkillMode);
        StyleSelectableChip(_sandboxSectionHandBtn, !_sandboxToStash);
        StyleSelectableChip(_sandboxSectionStashBtn, _sandboxToStash);
    }

    private void RefreshSandboxTabUi()
    {
        if (_sandboxTabRoot == null) return;
        RefreshSandboxControlsVisual();

        bool isSandbox = IsCurrentRunSandboxMode();
        if (_sandboxStatusBannerText != null)
        {
            _sandboxStatusBannerText.text = isSandbox
                ? "当前处于「沙盒实验室」对局：全部发卡/发技能、满金满血与自镜像测试已就绪。"
                : "当前非沙盒对局（沙盒发卡/调数值仅在「沙盒实验室」对局中激活，确保标准对局与榜单绝对纯净；可点右上按钮将下局切为沙盒）。";
            _sandboxStatusBannerText.color = isSandbox ? NativeUguiFactory.ColEmeraldText : NativeUguiFactory.ColCream;
        }

        RebuildSandboxSearchMatches();
        RebuildSandboxModQuickList();
    }

    private void RebuildSandboxSearchMatches()
    {
        if (_sandboxSearchMatchesContainer == null) return;
        ClearChildren(_sandboxSearchMatchesContainer);

        var source = _sandboxGrantSkillMode ? _catalog?.Skills : _catalog?.Items;
        if (source == null || source.Count == 0)
        {
            _ui.CreateText("Loading", _sandboxSearchMatchesContainer, "正在同步全库卡牌/技能目录（也可使用上方输入框按中文名/ID 直发）...", 12.5f, NativeUguiFactory.ColMuted);
            return;
        }

        string q = (_sandboxSearchInput?.text ?? string.Empty).Trim();
        string curHero = DetectCurrentHero();
        var matches = new List<CatalogCardEntry>(24);
        for (int i = 0; i < source.Count && matches.Count < 24; i++)
        {
            var e = source[i];
            if (e == null) continue;
            if (!string.IsNullOrEmpty(q))
            {
                bool hit = (!string.IsNullOrEmpty(e.NameZh) && e.NameZh.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (!string.IsNullOrEmpty(e.Id) && e.Id.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (!string.IsNullOrEmpty(e.Hero) && FormatHeroZh(e.Hero).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                if (!hit) continue;
            }
            else if (!string.IsNullOrEmpty(curHero) && !string.IsNullOrEmpty(e.Hero)
                     && !string.Equals(e.Hero, curHero, StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(e.Hero, "Common", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            matches.Add(e);
        }

        if (matches.Count == 0)
        {
            _ui.CreateText("NoMatch", _sandboxSearchMatchesContainer, "未找到匹配条目，请尝试缩短中文关键词或切换「发物品 / 发技能」。", 12.5f, NativeUguiFactory.ColMuted);
            return;
        }

        for (int i = 0; i < matches.Count; i++)
        {
            var entry = matches[i];
            var row = _ui.CreateHorizontalRow("SbMatch_" + i, _sandboxSearchMatchesContainer, spacing: 6f);
            string heroZh = string.IsNullOrWhiteSpace(entry.Hero) ? "通用" : FormatHeroZh(entry.Hero);
            string sizePart = _sandboxGrantSkillMode ? "技能" : TranslateSizeZh(entry.Size);
            var lbl = _ui.CreateText("Lbl", row.transform,
                $"• [{heroZh}/{sizePart}] {entry.NameZh}（{entry.Id}）", 12.5f, NativeUguiFactory.ColCream, wrap: false);
            lbl.overflowMode = TextOverflowModes.Ellipsis;
            NativeUguiFactory.SetLayout(lbl.gameObject, flexW: 1f, minH: 24f);

            var btnGrant = _ui.CreateButton("Grant", row.transform, _sandboxGrantSkillMode ? "发技能" : (_sandboxToStash ? "发到背包" : "发到手牌"), 11.5f,
                NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
                {
                    string tier = Tiers[Math.Clamp(_sandboxTierIdx, 0, Tiers.Length - 1)];
                    string sec = _sandboxGrantSkillMode ? "Skill" : (_sandboxToStash ? "Stash" : "Hand");
                    SendSandboxApi("/api/sandbox/grant-card",
                        new { templateId = entry.Id, tier, section = sec },
                        $"已发放 {entry.NameZh}（{TranslateTierZh(tier)}）");
                }, NativeUguiFactory.ColGold, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(btnGrant.Root, minW: 76f, prefW: 84f, minH: 24f);
        }
    }

    private void RebuildSandboxModQuickList()
    {
        if (_sandboxModQuickListContainer == null) return;
        ClearChildren(_sandboxModQuickListContainer);
        var contents = ModContentSyncClient.Instance.GetCustomContentsSnapshot();
        var grantable = contents.Where(c =>
            string.Equals(c.CardType, "Item", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.CardType, "Skill", StringComparison.OrdinalIgnoreCase)).Take(16).ToList();

        if (grantable.Count == 0)
        {
            _ui.CreateText("Empty", _sandboxModQuickListContainer, "当前无自定义 Mod 物品/技能（可在「Mod」页签启用 Mod 后自动显示）。", 12f, NativeUguiFactory.ColMuted);
            return;
        }

        for (int i = 0; i < grantable.Count; i++)
        {
            var c = grantable[i];
            var row = _ui.CreateHorizontalRow("SbMod_" + i, _sandboxModQuickListContainer, spacing: 6f);
            var lbl = _ui.CreateText("Lbl", row.transform,
                $"• [{TranslateCardTypeZh(c.CardType)}] {c.NameZh}（{c.CustomId}）", 12.2f, NativeUguiFactory.ColCream, wrap: false);
            lbl.overflowMode = TextOverflowModes.Ellipsis;
            NativeUguiFactory.SetLayout(lbl.gameObject, flexW: 1f, minH: 24f);

            var grantBtn = _ui.CreateButton("Grant", row.transform, "一键发放", 11.5f,
                NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
                {
                    string tier = Tiers[Math.Clamp(_sandboxTierIdx, 0, Tiers.Length - 1)];
                    string sec = string.Equals(c.CardType, "Skill", StringComparison.OrdinalIgnoreCase)
                        ? "Skill"
                        : (_sandboxToStash ? "Stash" : "Hand");
                    SendSandboxApi("/api/sandbox/grant-card",
                        new { templateId = c.CustomId, tier, section = sec },
                        $"已发放自定义卡 {c.NameZh}");
                }, NativeUguiFactory.ColGold, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(grantBtn.Root, minW: 72f, prefW: 78f, minH: 24f);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 一级 Tab 3：Mod（单局勾选 + 启停 + 快捷删除卸载 + 无 Mod 单行提示）
    // ═════════════════════════════════════════════════════════════════════════

    private void BuildWorkshopAndModCenterTab(Transform parent)
    {
        _workshopTabRoot = _ui.CreateVerticalGroup("WorkshopTabRoot", parent, spacing: 10f);

        // 1. 紧凑顶部同步条（移除重复的换服卡与社区上传大卡，换服与安装归口 Hub → Mod 与换肤）
        var syncCard = _ui.CreateCard("WorkshopSyncCard", _workshopTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        var hdr = _ui.CreateHorizontalRow("SyncHdr", syncCard.transform, spacing: 8f);
        var title = _ui.CreateText("Title", hdr.transform, "Mod 与纯视觉换肤（单局勾选 · 启停 · 快捷删除）", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(title.gameObject, flexW: 1f, minH: 26f);

        var btnSyncNow = _ui.CreateButton("BtnSyncMods", hdr.transform, "同步 Mod", 12.5f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
            {
                SetStatus("正在从服务端同步 Mod 清单、视觉皮肤与词典...", isError: false);
                _ = Task.Run(async () =>
                {
                    bool ok = false;
                    try
                    {
                        ok = await ModContentSyncClient.Instance
                            .SyncAllAsync(forceRefresh: true, HttpClientHub.ShutdownToken)
                            .ConfigureAwait(false);
                    }
                    catch { }
                    _pendingUpdates.Enqueue(() =>
                    {
                        SetStatus(ok ? "服务端 Mod 清单、视觉皮肤与词典已刷新同步" : "同步 Mod 清单失败，请检查服务端连接", !ok);
                        RefreshWorkshopTabUi();
                    });
                });
            }, NativeUguiFactory.ColGold);
        NativeUguiFactory.SetLayout(btnSyncNow.Root, minW: 92f, prefW: 100f, minH: 28f);

        var btnServerReload = _ui.CreateButton("BtnServerReload", hdr.transform, "服务端热重载", 12.5f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                _ = Task.Run(async () =>
                {
                    var resp = await NameAuth.PostJsonAsync("/api/mods/reload", new { }).ConfigureAwait(false);
                    if (resp.Ok)
                    {
                        await ModContentSyncClient.Instance.SyncAllAsync(forceRefresh: true, HttpClientHub.ShutdownToken).ConfigureAwait(false);
                    }
                    _pendingUpdates.Enqueue(() =>
                    {
                        SetStatus(resp.Ok ? "服务端 Mod 与四层词典热重载成功" : "服务端热重载失败：" + resp.Error, !resp.Ok);
                        RefreshWorkshopTabUi();
                    });
                });
            }, NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(btnServerReload.Root, minW: 108f, prefW: 116f, minH: 28f);

        _workshopSyncSummaryText = _ui.CreateText("SyncSummary", syncCard.transform, "同步状态：准备就绪", 12.5f, NativeUguiFactory.ColMuted);

        bool acceptInit = BazaarLauncherPlugin.AcceptServerMods == null || BazaarLauncherPlugin.AcceptServerMods.Value;
        _modAcceptServerToggle = _ui.CreateToggle("TogAcceptServerMods", syncCard.transform,
            "允许接收服务端下发的 Mod 贴图与文案（换服与导入新 Mod 请前往 Hub → Mod 与换肤）",
            acceptInit,
            v =>
            {
                BazaarLauncherPlugin.SetAcceptServerMods(v);
                SetStatus(v ? "已开启接收服务端 Mod，正在重新同步" : "已关闭接收服务端 Mod，已清掉同步覆盖", isError: false);
                RefreshWorkshopTabUi();
            }, fontSize: 12.8f);

        // 2. 已安装 Mod 列表（含单局勾选、启停与快捷删除卸载）
        var serverModsCard = _ui.CreateCard("ServerModsCard", _workshopTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        _ui.CreateText("Title", serverModsCard.transform, "已安装 Mod 列表（纯视觉换肤包自动置顶 · 勾选后随下局规则生效）", 14.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _serverModsListContainer = _ui.CreateVerticalGroup("ServerModsList", serverModsCard.transform, spacing: 5f).transform;

        // 3. 折叠区：本地外部 DLL 重载与第三方扩展工作区（默认收起零噪音）
        _modAdvancedFoldBtn = _ui.CreateButton("BtnModAdvFold", _workshopTabRoot.transform,
            "▸ 展开外部扩展 DLL 重载与第三方 Mod 工作区", 12.5f,
            NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColMuted, () =>
            {
                _modAdvancedFoldExpanded = !_modAdvancedFoldExpanded;
                if (_modAdvancedFoldGo != null) _modAdvancedFoldGo.SetActive(_modAdvancedFoldExpanded);
                if (_modAdvancedFoldBtn?.Label != null)
                {
                    _modAdvancedFoldBtn.Label.text = _modAdvancedFoldExpanded
                        ? "▾ 收起外部扩展 DLL 重载与第三方 Mod 工作区"
                        : "▸ 展开外部扩展 DLL 重载与第三方 Mod 工作区";
                }
                if (_mainScroll?.Content != null) LayoutRebuilder.ForceRebuildLayoutImmediate(_mainScroll.Content);
            }, NativeUguiFactory.ColGoldDim, align: TextAlignmentOptions.MidlineLeft, padH: 10, padV: 4);
        NativeUguiFactory.SetLayout(_modAdvancedFoldBtn.Root, flexW: 1f, minH: 28f);

        _modAdvancedFoldGo = _ui.CreateCard("ExternalModTabsCard", _workshopTabRoot.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 8, spacing: 6f);
        var extTopRow = _ui.CreateHorizontalRow("ExtTopRow", _modAdvancedFoldGo.transform, spacing: 8f);
        var extLbl = _ui.CreateText("Title", extTopRow.transform, "第三方 Mod 扩展自定义工作区（INativeUiHost.RegisterWorkshopTab）", 13f, NativeUguiFactory.ColMuted);
        NativeUguiFactory.SetLayout(extLbl.gameObject, flexW: 1f, minH: 24f);
        var btnExtReload = _ui.CreateButton("BtnExtReload", extTopRow.transform, "热重载外部 DLL", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                int n = BazaarLauncherPlugin.Host?.ReloadExternalMods() ?? 0;
                SetStatus($"已完成本地外部 Mod 影子热重载，当前共加载 {n} 个外部扩展", isError: false);
                RefreshWorkshopTabUi();
            }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnExtReload.Root, minW: 112f, prefW: 120f, minH: 24f);

        _externalModTabsContainer = _ui.CreateVerticalGroup("ExtTabsHost", _modAdvancedFoldGo.transform, spacing: 4f).transform;
        _modAdvancedFoldGo.SetActive(false);

        _workshopTabRoot.SetActive(false);
    }

    private void SendSandboxApi(string endpoint, object payload, string okMsg)
    {
        _ = Task.Run(async () =>
        {
            var resp = await NameAuth.PostJsonAsync(endpoint, payload).ConfigureAwait(false);
            JObject obj = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(resp.Body))
                    obj = JObject.Parse(resp.Body);
            }
            catch { }

            bool forceSyncRequired = resp.Ok && ((bool?)obj?["forceSyncRequired"] ?? false);
            string runId = (string)obj?["data"]?["runId"];
            string msgZh = (string)obj?["messageZh"];
            string errZh = (string)obj?["error"] ?? msgZh ?? resp.Error;

            // 先同步最新的实例视觉绑定，确保新生成的 Mod 卡实例能立即套上自定义 PNG 与中文文案
            if (forceSyncRequired)
            {
                try
                {
                    await ModContentSyncClient.Instance
                        .SyncActiveBindingsAsync(runId, HttpClientHub.ShutdownToken)
                        .ConfigureAwait(false);
                }
                catch { }
            }

            _pendingUpdates.Enqueue(() =>
            {
                if (resp.Ok)
                {
                    string displayMsg = !string.IsNullOrWhiteSpace(msgZh) ? msgZh : okMsg;
                    if (forceSyncRequired)
                    {
                        bool inRun = GameInspector.IsActiveInRunState(
                            GameInspector.GetActiveSceneName(),
                            GameInspector.GetAppStateName());

                        if (!inRun)
                        {
                            displayMsg += "（当前未处于局内，进局后会自动同步）";
                        }
                        else if (IsInActiveCombatPlayback())
                        {
                            displayMsg += "（正在播战斗，战后或下次操作会自动同步到棋盘）";
                        }
                        else if (TrySendSandboxSyncCheatOnMainThread())
                        {
                            StartCoroutine(ReapplySandboxVisualsDelayedCoroutine());
                        }
                        else
                        {
                            displayMsg += "（已写入对局，下次任意操作将自动同步到棋盘）";
                        }
                    }

                    if (_sandboxResultText != null) _sandboxResultText.text = displayMsg;
                    SetStatus(displayMsg, false);
                    ShowToastBanner(Truncate(displayMsg, 64), isError: false);
                }
                else
                {
                    string displayErr = !string.IsNullOrWhiteSpace(errZh) ? errZh : "沙盒请求失败";
                    if (_sandboxResultText != null) _sandboxResultText.text = $"沙盒提示：{displayErr}";
                    SetStatus("沙盒调用未生效：" + Truncate(displayErr, 72), true);
                    ShowToastBanner(Truncate(displayErr, 64), isError: true);
                }
            });
        });
    }

    private static bool TrySendSandboxSyncCheatOnMainThread()
    {
        try
        {
            var cmd = GameInspector.GetCmdCached();
            if (cmd == null) return false;
            var sendCheat = cmd.GetType().GetMethod("SendCheat");
            if (sendCheat == null) return false;
            sendCheat.Invoke(cmd, new object[] { new List<string> { "sandbox_sync" } });
            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[SandboxSync] 发送 sandbox_sync 失败：{ex.Message}");
            return false;
        }
    }

    private IEnumerator ReapplySandboxVisualsDelayedCoroutine()
    {
        CustomContentVisualModule.Instance?.ReapplyActiveVisualsOnMainThread();
        yield return new WaitForSecondsRealtime(0.35f);
        CustomContentVisualModule.Instance?.ReapplyActiveVisualsOnMainThread();
        yield return new WaitForSecondsRealtime(0.65f);
        CustomContentVisualModule.Instance?.ReapplyActiveVisualsOnMainThread();
    }

    private void RefreshWorkshopTabUi()
    {
        if (_workshopTabRoot == null) return;

        var sync = ModContentSyncClient.Instance;
        int boundVisuals = CustomContentVisualModule.Instance?.GetRegisteredBindingCount() ?? 0;
        int l10nEntries = LocalizationOverlayModule.Instance?.OverlayEntryCount ?? 0;
        if (_workshopSyncSummaryText != null)
        {
            _workshopSyncSummaryText.text =
                $"{sync.LastSyncSummary} | 生效卡图覆盖: {boundVisuals} 条 | 外挂四层词典: {l10nEntries} 条（rev={LocalizationOverlayModule.Instance?.OverlayRevision ?? "-"}）";
        }
        if (_modAcceptServerToggle?.Toggle != null && BazaarLauncherPlugin.AcceptServerMods != null)
        {
            _modAcceptServerToggle.Toggle.SetIsOnWithoutNotify(BazaarLauncherPlugin.AcceptServerMods.Value);
        }

        // 刷新已安装 Mod 列表（单局勾选 + 启停 + 二次确认快捷删除卸载）
        if (_serverModsListContainer != null)
        {
            ClearChildren(_serverModsListContainer);
            var serverMods = sync.GetServerModsSnapshot();
            if (serverMods.Count == 0)
            {
                // 无已装 Mod 时单行紧凑提示，零空间浪费
                _ui.CreateText("Empty", _serverModsListContainer,
                    "暂未安装 Mod · 请前往 Hub → Mod 与换肤 安装或导入",
                    13f, NativeUguiFactory.ColMuted);
            }
            else
            {
                _normalRules?.EnsureCollections();
                var orderedMods = serverMods
                    .OrderByDescending(x => x.IsVisualOnly)
                    .ThenByDescending(x => x.Enabled)
                    .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                float now = Time.unscaledTime;
                foreach (var m in orderedMods)
                {
                    var captured = m;
                    var row = _ui.CreateHorizontalRow("SrvMod_" + captured.Id, _serverModsListContainer, spacing: 6f);

                    bool isSelectedForRun = _normalRules?.SelectedModIds != null
                        && _normalRules.SelectedModIds.Any(id => string.Equals(id, captured.Id, StringComparison.OrdinalIgnoreCase));
                    var runChk = _ui.CreateToggle("RunSel_" + captured.Id, row.transform, "本局", isSelectedForRun, v =>
                    {
                        if (_normalRules == null) return;
                        _normalRules.EnsureCollections();
                        _normalRules.SelectedModIds.RemoveAll(id => string.Equals(id, captured.Id, StringComparison.OrdinalIgnoreCase));
                        if (v) _normalRules.SelectedModIds.Add(captured.Id);
                        MarkNormalRulesDirtyAndRefresh();
                        SetStatus(v ? $"已勾选「{captured.Name}」随下局规则生效" : $"已取消下局勾选「{captured.Name}」", isError: false);
                    }, fontSize: 12f);
                    NativeUguiFactory.SetLayout(runChk.Root, minW: 62f, prefW: 66f, minH: 26f);

                    string badge = captured.Enabled ? "[已启用]" : "[已停用]";
                    string visualTag = captured.IsVisualOnly
                        ? " <color=#F472B6><b>[🎨 纯视觉换肤 · 不污染榜单与镜像]</b></color>"
                        : string.Empty;
                    string statsText = captured.IsVisualOnly
                        ? $"立绘 {captured.HeroPortraitCount} / 改图 {captured.CardPatchCount} / 贴图 {captured.AssetCount}"
                        : $"卡牌 {captured.CustomCardCount} / 事件 {captured.CustomEventCount} / 贴图 {captured.AssetCount}";
                    var info = _ui.CreateText(
                        "Info",
                        row.transform,
                        $"{badge}{visualTag} {captured.Name} v{captured.Version}（{captured.Id}）· {statsText}",
                        12.8f,
                        captured.Enabled
                            ? (captured.IsVisualOnly ? NativeUguiFactory.ColCream : NativeUguiFactory.ColEmeraldText)
                            : NativeUguiFactory.ColMuted,
                        wrap: true);
                    NativeUguiFactory.SetLayout(info.gameObject, flexW: 1f, minH: 26f);

                    var toggleBtn = _ui.CreateButton("Toggle", row.transform, captured.Enabled ? "停用" : "启用", 12f,
                        captured.Enabled ? NativeUguiFactory.ColDangerBg : NativeUguiFactory.ColGoldBtn,
                        NativeUguiFactory.ColBtnHover, Color.white, () =>
                        {
                            _ = Task.Run(async () =>
                            {
                                var resp = await NameAuth.PostJsonAsync(
                                    $"/api/mods/{Uri.EscapeDataString(captured.Id)}/toggle",
                                    new { enabled = !captured.Enabled }).ConfigureAwait(false);
                                if (resp.Ok)
                                {
                                    await ModContentSyncClient.Instance.SyncAllAsync(forceRefresh: true, HttpClientHub.ShutdownToken).ConfigureAwait(false);
                                }
                                _pendingUpdates.Enqueue(() =>
                                {
                                    string nextState = !captured.Enabled ? "启用" : "停用";
                                    SetStatus(resp.Ok ? $"已{nextState}「{captured.Name}」并刷新客户端贴图资源" : "切换 Mod 状态失败：" + resp.Error, !resp.Ok);
                                    RefreshWorkshopTabUi();
                                });
                            });
                        }, padH: 8, padV: 2);
                    NativeUguiFactory.SetLayout(toggleBtn.Root, minW: 62f, prefW: 68f, minH: 26f);

                    // 快捷删除卸载（系统内置 Mod 不可删除；普通 Mod 需 5 秒内二次确认防误删）
                    if (!ModContentSyncClient.IsSystemBuiltinModId(captured.Id))
                    {
                        bool confirming = string.Equals(_modPendingDeleteId, captured.Id, StringComparison.OrdinalIgnoreCase)
                            && now <= _modPendingDeleteUntil;
                        var delBtn = _ui.CreateButton("Delete", row.transform, confirming ? "确认删除?" : "删除", 12f,
                            confirming ? new Color(0.68f, 0.14f, 0.16f, 1f) : NativeUguiFactory.ColBtnNormal,
                            new Color(0.56f, 0.16f, 0.18f, 1f),
                            confirming ? Color.white : new Color(0.98f, 0.72f, 0.72f, 1f),
                            () => OnDeleteModButtonClicked(captured.Id, captured.Name),
                            borderColor: NativeUguiFactory.ColDangerBorder,
                            fontStyle: confirming ? FontStyles.Bold : FontStyles.Normal,
                            padH: 6,
                            padV: 2);
                        NativeUguiFactory.SetLayout(delBtn.Root, minW: confirming ? 76f : 56f, prefW: confirming ? 82f : 62f, minH: 26f);
                    }
                }
            }
        }

        // 渲染第三方 Mod 注册的扩展工坊页签
        if (_externalModTabsContainer != null)
        {
            var extTabs = NativeMenuEmbedModule.Instance?.GetRegisteredWorkshopTabs();
            if (extTabs != null && extTabs.Count > 0)
            {
                ClearChildren(_externalModTabsContainer);
                foreach (var t in extTabs)
                {
                    var box = _ui.CreateVerticalGroup("ExtTab_" + t.Id, _externalModTabsContainer, spacing: 4f);
                    _ui.CreateText("Title", box.transform, t.Title, 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
                    try { t.BuildBody?.Invoke(box.GetComponent<RectTransform>()); t.OnRefresh?.Invoke(); }
                    catch (Exception ex) { _ui.CreateText("Err", box.transform, "渲染异常：" + ex.Message, 12f, NativeUguiFactory.ColErrorText); }
                }
            }
        }
    }

    private void OnDeleteModButtonClicked(string modId, string modName)
    {
        if (string.IsNullOrWhiteSpace(modId)) return;
        float now = Time.unscaledTime;
        if (!string.Equals(_modPendingDeleteId, modId, StringComparison.OrdinalIgnoreCase) || now > _modPendingDeleteUntil)
        {
            _modPendingDeleteId = modId;
            _modPendingDeleteUntil = now + 5f;
            SetStatus($"确认删除卸载 Mod「{modName}」？5 秒内再次点击「确认删除?」执行。", isError: true);
            RefreshWorkshopTabUi();
            return;
        }

        _modPendingDeleteId = string.Empty;
        _modPendingDeleteUntil = 0f;
        SetStatus($"正在删除卸载 Mod「{modName}」...", isError: false);

        _ = Task.Run(async () =>
        {
            var resp = await NameAuth.DeleteJsonAsync($"/api/workshop/mods/{Uri.EscapeDataString(modId)}", HttpClientHub.ShutdownToken).ConfigureAwait(false);
            if (resp.Ok)
            {
                try { await ModContentSyncClient.Instance.SyncAllAsync(forceRefresh: true, HttpClientHub.ShutdownToken).ConfigureAwait(false); }
                catch { }
            }
            _pendingUpdates.Enqueue(() =>
            {
                if (resp.Ok)
                {
                    _normalRules?.SelectedModIds?.RemoveAll(id => string.Equals(id, modId, StringComparison.OrdinalIgnoreCase));
                    SetStatus($"已删除卸载 Mod「{modName}」并刷新清单", isError: false);
                    ShowToastBanner($"已卸载 Mod：{modName}", isError: false);
                }
                else
                {
                    string reason = (resp.StatusCode == 403 || resp.StatusCode == 405)
                        ? "当前联机服为只读/无删除权限（可在 Hub → Mod 与换肤清理本地缓存）"
                        : Truncate(resp.Error, 64);
                    SetStatus("删除 Mod 失败：" + reason, isError: true);
                    ShowToastBanner("删除 Mod 失败：" + Truncate(reason, 48), isError: true);
                }
                RefreshWorkshopTabUi();
            });
        });
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 页签 4：多人社交与观战（房间浏览、密码建房/加房、实时聊天与播报、观战回放、排行榜）
    // ═════════════════════════════════════════════════════════════════════════

    private void BuildSocialAndSpectateTab(Transform parent)
    {
        _socialTabRoot = _ui.CreateVerticalGroup("SocialTabRoot", parent, spacing: 10f);

        // 0. 紧凑全局指引与一键故障上报条（对齐三层心智，保留「一键上报云端」架构契约入口）
        var guideCard = _ui.CreateCard("SocialGuideAndSupportCard", _socialTabRoot.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 8, spacing: 6f);
        var guideRow = _ui.CreateHorizontalRow("GuideRow", guideCard.transform, spacing: 8f);
        var guideTxt = _ui.CreateText("GuideText", guideRow.transform,
            "设置已归入原版「ESC → 设置 → 大盗扎」 · 工坊/编排台请从 Hub 或外部浏览器打开",
            12.5f, NativeUguiFactory.ColCream, wrap: true);
        NativeUguiFactory.SetLayout(guideTxt.gameObject, flexW: 1f, minH: 28f);

        var btnOpenSettings = _ui.CreateButton("BtnSocialOpenSettings", guideRow.transform, "打开原版设置", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold,
            OpenNativeGameSettings, NativeUguiFactory.ColGoldDim, FontStyles.Bold, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnOpenSettings.Root, minW: 102f, prefW: 110f, minH: 28f);

        var btnUploadDiag = _ui.CreateButton("BtnUploadDiag", guideRow.transform, "一键上报云端", 12f,
            new Color(0.11f, 0.42f, 0.30f, 1f), new Color(0.16f, 0.54f, 0.39f, 1f), Color.white,
            UploadDiagnosticReportToServer, NativeUguiFactory.ColEmeraldText, FontStyles.Bold, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnUploadDiag.Root, minW: 108f, prefW: 116f, minH: 28f);

        var btnExportDiag = _ui.CreateButton("BtnExportDiag", guideRow.transform, "导出诊断包", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream,
            ExportDiagnosticReportToDisk, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnExportDiag.Root, minW: 92f, prefW: 98f, minH: 28f);

        // 1. 公开房 / 密码房快速创建与加入
        var roomCard = _ui.CreateCard("SocialRoomsCard", _socialTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 8f);
        var roomHeader = _ui.CreateHorizontalRow("Header", roomCard.transform, spacing: 8f);
        var roomTitle = _ui.CreateText("Title", roomHeader.transform, "联机公开房 / 密码房浏览器", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(roomTitle.gameObject, flexW: 1f, minH: 26f);

        var btnRefreshSocial = _ui.CreateButton("BtnRefreshSocial", roomHeader.transform, "刷新全部社交数据", 12.5f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, RefreshSocialTabData, NativeUguiFactory.ColGold);
        NativeUguiFactory.SetLayout(btnRefreshSocial.Root, minW: 148f, prefW: 156f, minH: 28f);

        var createRow = _ui.CreateHorizontalRow("CreateRow", roomCard.transform, spacing: 6f);
        _socialRoomNameInput = _ui.CreateInputField("RoomName", createRow.transform, "房间名称（例如 周末大乱斗赛）", "", fontSize: 13.5f, charLimit: 32);
        NativeUguiFactory.SetLayout(_socialRoomNameInput.gameObject, minW: 200f, flexW: 1f, minH: 28f, prefH: 28f);
        _socialRoomPwdInput = _ui.CreateInputField("RoomPwd", createRow.transform, "可选密码", "", fontSize: 13.5f, charLimit: 32);
        NativeUguiFactory.SetLayout(_socialRoomPwdInput.gameObject, minW: 120f, prefW: 130f, minH: 28f, prefH: 28f);
        var btnCreateRoom = _ui.CreateButton("BtnCreate", createRow.transform, "创建房间", 12.5f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, CreateSocialLobbyAsync, NativeUguiFactory.ColGold);
        NativeUguiFactory.SetLayout(btnCreateRoom.Root, minW: 96f, prefW: 102f, minH: 28f);

        var joinRow = _ui.CreateHorizontalRow("JoinRow", roomCard.transform, spacing: 6f);
        _socialJoinCodeInput = _ui.CreateInputField("JoinCode", joinRow.transform, "输入 6 位房间码", "", fontSize: 13.5f, charLimit: 16);
        NativeUguiFactory.SetLayout(_socialJoinCodeInput.gameObject, minW: 160f, prefW: 180f, minH: 28f, prefH: 28f);
        _socialJoinPwdInput = _ui.CreateInputField("JoinPwd", joinRow.transform, "房间密码（无则留空）", "", fontSize: 13.5f, charLimit: 32);
        NativeUguiFactory.SetLayout(_socialJoinPwdInput.gameObject, minW: 150f, flexW: 1f, minH: 28f, prefH: 28f);
        var btnJoinRoom = _ui.CreateButton("BtnJoin", joinRow.transform, "密码加入", 12.5f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                JoinSocialLobbyAsync(_socialJoinCodeInput?.text?.Trim(), _socialJoinPwdInput?.text?.Trim());
            }, NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(btnJoinRoom.Root, minW: 96f, prefW: 102f, minH: 28f);

        _socialLobbiesContainer = _ui.CreateVerticalGroup("LobbiesList", roomCard.transform, spacing: 4f).transform;

        // 2. 实时房间/世界聊天与全服战况播报（对接 /api/social/chat、/api/lobbies/{id}/chat 与 SSE）
        var chatCard = _ui.CreateCard("SocialChatCard", _socialTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        var chatHdr = _ui.CreateHorizontalRow("ChatHdr", chatCard.transform, spacing: 8f);
        var chatTitle = _ui.CreateText("Title", chatHdr.transform, "实时聊天与系统战况播报（支持 SSE 推送）", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(chatTitle.gameObject, flexW: 1f, minH: 26f);

        var btnChLobby = _ui.CreateButton("BtnChLobby", chatHdr.transform, "房间频道", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                _activeChatChannel = "lobby";
                EnsureSocialSseSubscribed();
                RefreshSocialChatAsync();
            });
        NativeUguiFactory.SetLayout(btnChLobby.Root, minW: 82f, prefW: 86f, minH: 26f);

        var btnChGlobal = _ui.CreateButton("BtnChGlobal", chatHdr.transform, "世界/播报", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                _activeChatChannel = "global";
                EnsureSocialSseSubscribed();
                RefreshSocialChatAsync();
            });
        NativeUguiFactory.SetLayout(btnChGlobal.Root, minW: 86f, prefW: 92f, minH: 26f);

        _socialChatMessagesContainer = _ui.CreateVerticalGroup("ChatMessages", chatCard.transform, spacing: 3f).transform;

        var sendRow = _ui.CreateHorizontalRow("SendRow", chatCard.transform, spacing: 6f);
        _socialChatInput = _ui.CreateInputField("ChatInput", sendRow.transform, "输入聊天消息（最多 200 字，自动防富文本注入）...", "", fontSize: 13.5f, charLimit: 200);
        NativeUguiFactory.SetLayout(_socialChatInput.gameObject, minW: 320f, flexW: 1f, minH: 30f, prefH: 30f);
        var btnSendChat = _ui.CreateButton("BtnSendChat", sendRow.transform, "发送", 13f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, SendSocialChatMessageAsync, NativeUguiFactory.ColGold);
        NativeUguiFactory.SetLayout(btnSendChat.Root, minW: 84f, prefW: 88f, minH: 30f);

        // 3. 实时观战入口与历史战报回放
        var specCard = _ui.CreateCard("SocialSpectateCard", _socialTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        _ui.CreateText("Title", specCard.transform, "实时观战对局列表 & 我的历史战报回放", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _socialSpectateContainer = _ui.CreateVerticalGroup("SpectateList", specCard.transform, spacing: 4f).transform;
        _socialReplaysContainer = _ui.CreateVerticalGroup("ReplaysList", specCard.transform, spacing: 4f).transform;

        // 4. 模式排行榜（D6-P1-11：完整补齐全部 8 榜：无尽/Boss车轮/每日/排位/肉鸽词条/跨职业/海克斯强化/锦标赛）
        var lbCard = _ui.CreateCard("SocialLeaderboardCard", _socialTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        var lbTitle = _ui.CreateText("Title", lbCard.transform, "玩法模式排行榜（8 大全模式榜单）", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(lbTitle.gameObject, minH: 24f);

        var lbRow1 = _ui.CreateHorizontalRow("LbRow1", lbCard.transform, spacing: 6f);
        var lbRow2 = _ui.CreateHorizontalRow("LbRow2", lbCard.transform, spacing: 6f);
        _leaderboardTabButtons.Clear();
        for (int bi = 0; bi < LeaderboardBoards.Length; bi++)
        {
            string k = LeaderboardBoards[bi].Key;
            string label = LeaderboardBoards[bi].LabelZh;
            Transform rowParent = bi < 4 ? lbRow1.transform : lbRow2.transform;
            var b = _ui.CreateButton("Lb_" + k, rowParent, label, 12f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    _activeLeaderboardKey = k;
                    RefreshLeaderboardAsync();
                }, borderColor: NativeUguiFactory.ColGoldDim);
            NativeUguiFactory.SetLayout(b.Root, minW: 100f, flexW: 1f, minH: 26f);
            _leaderboardTabButtons.Add((k, b));
        }
        _socialLeaderboardContainer = _ui.CreateVerticalGroup("LbList", lbCard.transform, spacing: 4f).transform;

        _socialTabRoot.SetActive(false);
    }

    private void RefreshSocialTabData()
    {
        EnsureSocialSseSubscribed();
        RefreshPublicLobbiesAsync();
        RefreshSocialChatAsync();
        RefreshSpectateAndReplaysAsync();
        RefreshLeaderboardAsync();
    }

    private void CreateSocialLobbyAsync()
    {
        string roomName = string.IsNullOrWhiteSpace(_socialRoomNameInput?.text)
            ? $"{NameAuth.CurrentUsername} 的自建房间"
            : _socialRoomNameInput.text.Trim();
        string pwd = _socialRoomPwdInput?.text?.Trim() ?? string.Empty;

        // D4-P1-4：在主线程捕获不可变规则快照，禁止在 Task.Run 后台读取可变 _normalRules / _lobbyRules
        // 同时过滤锦标赛冲突模式（沙盒/Boss车轮战/每日挑战），回落至 Standard 避免建房被服务端拦截
        int capSnap = Math.Clamp(_lobbyRules?.PlayerCap ?? 8, 2, 16);
        string rawMode = _normalRules?.SpecialModeId ?? "Standard";
        string modeSnap = IsTournamentIncompatibleMode(rawMode) ? "Standard" : rawMode;
        string presetSnap = _normalRules?.PresetId ?? "PureOfficial";
        var mutatorsSnap = _normalRules?.MutatorIds != null ? new List<string>(_normalRules.MutatorIds) : new List<string>();
        var modsSnap = _lobbyRules?.SelectedModIds != null ? new List<string>(_lobbyRules.SelectedModIds) : new List<string>();
        var startingEventsSnap = _normalRules?.StartingOfficialEventIds != null
            ? new List<string>(_normalRules.StartingOfficialEventIds)
            : new List<string>();
        bool allowMultiPartnerSnap = _normalRules?.AllowMultiplePartnerPortals == true;

        var rulesSnap = _normalRules != null ? _normalRules.Clone() : new CustomRunRuleSet();
        rulesSnap.SpecialModeId = modeSnap;
        rulesSnap.PresetId = presetSnap;
        rulesSnap.PlayerCap = capSnap;
        rulesSnap.MutatorIds = new List<string>(mutatorsSnap);
        rulesSnap.SelectedModIds = new List<string>(modsSnap);
        rulesSnap.StartingOfficialEventIds = new List<string>(startingEventsSnap);
        rulesSnap.AllowMultiplePartnerPortals = allowMultiPartnerSnap;
        rulesSnap.RefreshPowerFlag();

        _ = Task.Run(async () =>
        {
            var payload = new
            {
                name = roomName,
                password = string.IsNullOrEmpty(pwd) ? null : pwd,
                isPublic = true,
                playerCap = capSnap,
                modeId = modeSnap,
                presetId = presetSnap,
                mutatorIds = mutatorsSnap,
                selectedModIds = modsSnap,
                startingOfficialEventIds = startingEventsSnap,
                allowMultiplePartnerPortals = allowMultiPartnerSnap,
                rules = rulesSnap,
            };
            var resp = await NameAuth.PostJsonAsync("/lobbies", payload).ConfigureAwait(false);
            _pendingUpdates.Enqueue(() =>
            {
                SetStatus(resp.Ok ? $"已创建联机房间「{roomName}」" : "创建房间失败：" + resp.Error, !resp.Ok);
                if (resp.Ok) RefreshPublicLobbiesAsync();
            });
        });
    }

    private void JoinSocialLobbyAsync(string code, string password)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            SetStatus("请输入房间码", true);
            return;
        }

        _ = Task.Run(async () =>
        {
            var resp = await NameAuth.PostJsonAsync(
                $"/lobbies/{Uri.EscapeDataString(code)}/members",
                new { password = string.IsNullOrEmpty(password) ? null : password }).ConfigureAwait(false);
            _pendingUpdates.Enqueue(() =>
            {
                SetStatus(resp.Ok ? $"已加入房间 {code}" : "加入房间失败：" + resp.Error, !resp.Ok);
                if (resp.Ok)
                {
                    RefreshTournamentLobbyAsync(forceOverwriteHostDraft: false);
                    RefreshPublicLobbiesAsync();
                }
            });
        });
    }

    private void RefreshPublicLobbiesAsync()
    {
        _ = Task.Run(async () =>
        {
            var resp = await NameAuth.GetJsonAsync("/lobbies?limit=30&includeStartedSpectatable=true").ConfigureAwait(false);
            _pendingUpdates.Enqueue(() =>
            {
                if (_socialLobbiesContainer == null) return;
                ClearChildren(_socialLobbiesContainer);
                if (!resp.Ok || string.IsNullOrWhiteSpace(resp.Body))
                {
                    _ui.CreateText("Empty", _socialLobbiesContainer, "暂未获取到公开房间列表。", 12.5f, NativeUguiFactory.ColMuted);
                    return;
                }
                try
                {
                    var arr = JArray.Parse(resp.Body);
                    if (arr.Count == 0)
                    {
                        _ui.CreateText("Empty", _socialLobbiesContainer, "当前暂无公开房间，可在上方一键创建。", 12.5f, NativeUguiFactory.ColMuted);
                        return;
                    }
                    int shown = Math.Min(arr.Count, 12);
                    for (int i = 0; i < shown; i++)
                    {
                        if (arr[i] is not JObject lo) continue;
                        string code = (string)(lo["Code"] ?? lo["code"]) ?? "";
                        string name = (string)(lo["Name"] ?? lo["name"]) ?? code;
                        string host = (string)(lo["HostUsername"] ?? lo["hostUsername"]) ?? "-";
                        int joined = (int?)(lo["JoinedCount"] ?? lo["joinedCount"]) ?? 0;
                        int cap = (int?)(lo["MaxPlayers"] ?? lo["PlayerCap"] ?? lo["playerCap"]) ?? 8;
                        bool hasPwd = (bool?)(lo["HasPassword"] ?? lo["hasPassword"]) ?? false;
                        string mode = GetModeDisplayZh((string)(lo["ModeId"] ?? lo["modeId"]), (string)(lo["PresetId"] ?? lo["presetId"]));

                        var row = _ui.CreateHorizontalRow("Lobby_" + code, _socialLobbiesContainer, spacing: 6f);
                        string pwdBadge = hasPwd ? "[密码]" : "[公开]";
                        var txt = _ui.CreateText("Txt", row.transform,
                            $"{pwdBadge} {name}（房码 {code}）· 房主 {host} · {joined}/{cap}人 · {mode}",
                            12.5f, NativeUguiFactory.ColCream);
                        NativeUguiFactory.SetLayout(txt.gameObject, flexW: 1f, minH: 24f);

                        string c = code;
                        var btn = _ui.CreateButton("Join", row.transform, "加入", 12f,
                            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
                            {
                                JoinSocialLobbyAsync(c, _socialJoinPwdInput?.text?.Trim());
                            }, padH: 8, padV: 2);
                        NativeUguiFactory.SetLayout(btn.Root, minW: 56f, prefW: 60f, minH: 24f);
                    }
                }
                catch { }
            });
        });
    }

    private void RefreshSocialChatAsync()
    {
        string targetChannel = _activeChatChannel;
        string lobbyId = _currentLobby?.LobbyId ?? string.Empty;
        bool isLobbyChannel = string.Equals(targetChannel, "lobby", StringComparison.OrdinalIgnoreCase);

        if (isLobbyChannel && string.IsNullOrEmpty(lobbyId))
        {
            _socialMessages.Clear();
            RenderSocialChatLines();
            return;
        }

        _ = Task.Run(async () =>
        {
            var parsed = new List<(long Id, string Channel, string Sender, string Content)>();
            var seenIds = new HashSet<long>();

            void CollectFromJson(string body, string fallbackChannel)
            {
                if (string.IsNullOrWhiteSpace(body)) return;
                try
                {
                    var token = JToken.Parse(body);
                    JArray arr = token as JArray ?? token["messages"] as JArray ?? token["items"] as JArray;
                    if (arr == null) return;
                    foreach (var item in arr)
                    {
                        if (item is not JObject mo) continue;
                        long id = (long?)(mo["id"] ?? mo["Id"]) ?? 0L;
                        if (id > 0 && !seenIds.Add(id)) continue;
                        string ch = (string)(mo["channelType"] ?? mo["channel"]) ?? fallbackChannel;
                        string sender = (string)(mo["senderName"] ?? mo["sender"]) ?? "系统";
                        string content = (string)(mo["content"] ?? mo["message"]) ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(content)) continue;
                        parsed.Add((id, ch, sender, content));
                    }
                }
                catch { }
            }

            if (isLobbyChannel)
            {
                var resp = await NameAuth.GetJsonAsync($"/api/lobbies/{Uri.EscapeDataString(lobbyId)}/chat?limit=25").ConfigureAwait(false);
                if (resp.Ok) CollectFromJson(resp.Body, "lobby");
            }
            else
            {
                // 世界频道同时拉取玩家世界聊天与系统播报，按消息 ID 去重并按时间序合并，避免只拉公告导致玩家发言刷新消失
                var chatTask = NameAuth.GetJsonAsync("/api/social/chat?channel=global&limit=25");
                var annTask = NameAuth.GetJsonAsync("/api/social/announcements?limit=15");
                await Task.WhenAll(chatTask, annTask).ConfigureAwait(false);
                if (chatTask.Result.Ok) CollectFromJson(chatTask.Result.Body, "global");
                if (annTask.Result.Ok) CollectFromJson(annTask.Result.Body, "system");
            }

            parsed.Sort((a, b) => a.Id.CompareTo(b.Id));
            if (parsed.Count > 40)
            {
                parsed.RemoveRange(0, parsed.Count - 40);
            }

            _pendingUpdates.Enqueue(() =>
            {
                // 若拉取期间玩家已切换频道，丢弃过期结果防止串频
                if (!string.Equals(_activeChatChannel, targetChannel, StringComparison.OrdinalIgnoreCase))
                    return;

                _socialMessages.Clear();
                long maxId = Interlocked.Read(ref _lastSocialEventId);
                for (int i = 0; i < parsed.Count; i++)
                {
                    _socialMessages.Add(parsed[i]);
                    if (parsed[i].Id > maxId) maxId = parsed[i].Id;
                }
                if (maxId > 0) Interlocked.Exchange(ref _lastSocialEventId, maxId);
                RenderSocialChatLines();
            });
        });
    }

    private void UpsertSocialMessageOnMain(long id, string channel, string sender, string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return;
        if (id > 0)
        {
            for (int i = 0; i < _socialMessages.Count; i++)
            {
                if (_socialMessages[i].Id == id) return;
            }
            long curMax = Interlocked.Read(ref _lastSocialEventId);
            if (id > curMax) Interlocked.Exchange(ref _lastSocialEventId, id);
        }

        _socialMessages.Add((id, channel ?? _activeChatChannel, string.IsNullOrWhiteSpace(sender) ? "系统" : sender, content));
        if (_socialMessages.Count > 40) _socialMessages.RemoveAt(0);
    }

    private void SendSocialChatMessageAsync()
    {
        string raw = _socialChatInput?.text?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        string targetChannel = _activeChatChannel;
        string lobbyId = _currentLobby?.LobbyId ?? string.Empty;
        bool isLobbyChannel = string.Equals(targetChannel, "lobby", StringComparison.OrdinalIgnoreCase);
        if (isLobbyChannel && string.IsNullOrEmpty(lobbyId))
        {
            SetStatus("当前未加入锦标赛房间，无法在房间频道发言（可切换至「世界/播报」频道）。", true);
            return;
        }

        if (raw.Length > 200) raw = raw.Substring(0, 200);
        // 客户端二次剥离尖括号防 Unity TMP 富文本标签注入
        string clean = raw.Replace("<", "＜").Replace(">", "＞");
        if (_socialChatInput != null) _socialChatInput.text = string.Empty;

        _ = Task.Run(async () =>
        {
            string path = isLobbyChannel
                ? $"/api/lobbies/{Uri.EscapeDataString(lobbyId)}/chat"
                : "/api/social/chat";

            var resp = await NameAuth.PostJsonAsync(path, new { content = clean, channel = targetChannel }).ConfigureAwait(false);
            long msgId = 0L;
            string respChannel = targetChannel;
            string respSender = NameAuth.CurrentUsername;
            string respContent = clean;

            if (resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
            {
                try
                {
                    var jo = JObject.Parse(resp.Body);
                    msgId = (long?)(jo["id"] ?? jo["Id"]) ?? 0L;
                    respChannel = (string)(jo["channelType"] ?? jo["channel"]) ?? targetChannel;
                    respSender = (string)(jo["senderName"] ?? jo["sender"]) ?? respSender;
                    respContent = (string)(jo["content"] ?? jo["message"]) ?? clean;
                }
                catch { }
            }

            _pendingUpdates.Enqueue(() =>
            {
                if (resp.Ok)
                {
                    if (string.Equals(_activeChatChannel, targetChannel, StringComparison.OrdinalIgnoreCase))
                    {
                        UpsertSocialMessageOnMain(msgId, respChannel, respSender, respContent);
                        RenderSocialChatLines();
                    }
                }
                else
                {
                    SetStatus("发送消息失败：" + resp.Error, true);
                }
            });
        });
    }

    private void RenderSocialChatLines()
    {
        if (_socialChatMessagesContainer == null) return;
        ClearChildren(_socialChatMessagesContainer);
        if (_socialMessages.Count == 0)
        {
            string emptyHint = string.Equals(_activeChatChannel, "lobby", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(_currentLobby?.LobbyId)
                ? "当前未加入锦标赛房间，加入或创建房间后可开启房间频道聊天。"
                : "暂无聊天或系统播报消息。";
            _ui.CreateText("Empty", _socialChatMessagesContainer, emptyHint, 12.5f, NativeUguiFactory.ColMuted);
            return;
        }
        int start = Math.Max(0, _socialMessages.Count - 12);
        for (int i = start; i < _socialMessages.Count; i++)
        {
            var m = _socialMessages[i];
            bool isSys = string.Equals(m.Sender, "系统", StringComparison.Ordinal) || m.Channel == "system";
            _ui.CreateText(
                "Msg_" + i,
                _socialChatMessagesContainer,
                $"[{m.Sender}] {m.Content}",
                12.5f,
                isSys ? NativeUguiFactory.ColGold : NativeUguiFactory.ColCream);
        }
    }

    private void StopSocialSse()
    {
        var prev = Interlocked.Exchange(ref _socialSseHandle, null);
        prev?.CancelAndDisposeOnce();
        _subscribedSseKey = string.Empty;
    }

    private string ComputeDesiredSseTopic(out string sseUrl)
    {
        string baseUrl = NameAuth.GetServerBaseUrl();
        string lobbyId = _currentLobby?.LobbyId ?? string.Empty;
        bool useLobbyTopic = string.Equals(_activeChatChannel, "lobby", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(lobbyId);
        if (useLobbyTopic)
        {
            sseUrl = $"{baseUrl}/api/social/events?scope=lobby&lobbyId={Uri.EscapeDataString(lobbyId)}";
            return "lobby:" + lobbyId;
        }
        sseUrl = $"{baseUrl}/api/social/events?scope=global";
        return "global";
    }

    private void SyncSocialSseForLobbyOrPanelState()
    {
        bool shouldKeepAlive = (_isOpen && _activeTab == UiTab.Social)
            || IsActiveRunTournamentMode()
            || IsTournamentUiContext();
        if (!shouldKeepAlive)
        {
            StopSocialSse();
            return;
        }

        string desiredKey = ComputeDesiredSseTopic(out _);
        var current = Volatile.Read(ref _socialSseHandle);
        if (current == null || current.IsCancellationRequested
            || !string.Equals(_subscribedSseKey, desiredKey, StringComparison.Ordinal))
        {
            EnsureSocialSseSubscribed();
        }
    }

    private void EnsureSocialSseSubscribed()
    {
        string baseUrl = NameAuth.GetServerBaseUrl();
        if (string.IsNullOrWhiteSpace(baseUrl)) return;

        string desiredKey = ComputeDesiredSseTopic(out string sseUrl);
        var existing = Volatile.Read(ref _socialSseHandle);
        if (existing != null && !existing.IsCancellationRequested
            && string.Equals(_subscribedSseKey, desiredKey, StringComparison.Ordinal))
        {
            return;
        }

        _subscribedSseKey = desiredKey;
        Interlocked.Exchange(ref _lastSocialEventId, 0L);
        var handle = new SocialSseHandle(HttpClientHub.CreateLinkedCts());
        var token = handle.Cts.Token;
        // 无论旧句柄是否已请求取消，均通过原子交接确保旧 CTS 必被单次取消释放、零跨代污染零泄漏
        var prev = Interlocked.Exchange(ref _socialSseHandle, handle);
        prev?.CancelAndDisposeOnce();

        _ = Task.Run(async () =>
        {
            int backoffMs = 1000;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    bool receivedHealthyTraffic = false;
                    try
                    {
                        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, sseUrl);
                        NameAuth.ApplyAuthHeaders(req);
                        long lastId = Interlocked.Read(ref _lastSocialEventId);
                        if (lastId > 0)
                        {
                            req.Headers.TryAddWithoutValidation("Last-Event-ID", lastId.ToString());
                        }

                        using var resp = await HttpClientHub.SseClient.SendAsync(
                            req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode)
                        {
                            if ((int)resp.StatusCode == 404)
                            {
                                backoffMs = Math.Min(15000, Math.Max(backoffMs * 2, 5000));
                            }
                            else
                            {
                                backoffMs = Math.Min(15000, backoffMs * 2);
                            }
                            await Task.Delay(backoffMs, token).ConfigureAwait(false);
                            continue;
                        }

                        backoffMs = 1000;
                        receivedHealthyTraffic = true;

                        using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        // D4-P1-5：netstandard2.1 无 ReadLineAsync(ct)，移除同步阻塞的 reader.EndOfStream，
                        // 注册取消回调主动 Dispose(stream) 即时唤醒挂起的 ReadLineAsync，零线程挂死
                        using var cancelCloseReg = token.Register(() =>
                        {
                            try { stream.Dispose(); } catch { }
                        });
                        using var reader = new StreamReader(stream, Encoding.UTF8);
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
                            if (line.StartsWith("id:", StringComparison.Ordinal))
                            {
                                if (long.TryParse(line.Substring(3).Trim(), out long evId) && evId > 0)
                                {
                                    long curMax = Interlocked.Read(ref _lastSocialEventId);
                                    if (evId > curMax) Interlocked.Exchange(ref _lastSocialEventId, evId);
                                }
                                continue;
                            }
                            if (string.IsNullOrEmpty(line) || !line.StartsWith("data:", StringComparison.Ordinal)) continue;
                            string payload = line.Substring(5).Trim();
                            if (!payload.StartsWith("{", StringComparison.Ordinal)) continue;

                            try
                            {
                                var jo = JObject.Parse(payload);
                                long id = (long?)(jo["id"] ?? jo["Id"]) ?? 0L;
                                string ch = (string)(jo["channelType"] ?? jo["channel"]) ?? "system";
                                string sender = (string)(jo["senderName"] ?? jo["sender"]) ?? "系统";
                                string content = (string)(jo["content"] ?? jo["message"]) ?? string.Empty;
                                if (string.IsNullOrWhiteSpace(content)) continue;

                                if (id > 0)
                                {
                                    long curMax = Interlocked.Read(ref _lastSocialEventId);
                                    if (id > curMax) Interlocked.Exchange(ref _lastSocialEventId, id);
                                }

                                BazaarLauncherPlugin.Host?.EventBus.Publish(new SocialChatReceivedModEvent(id, ch, sender, content));
                                string capturedTopic = desiredKey;
                                _pendingUpdates.Enqueue(() =>
                                {
                                    if (!string.Equals(_subscribedSseKey, capturedTopic, StringComparison.Ordinal))
                                        return;
                                    UpsertSocialMessageOnMain(id, ch, sender, content);
                                    if (_isOpen && _activeTab == UiTab.Social) RenderSocialChatLines();
                                });
                            }
                            catch { }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch
                    {
                        // 网络闪断或服务端重启：按指数退避重连
                    }

                    if (token.IsCancellationRequested) break;
                    if (!receivedHealthyTraffic)
                    {
                        backoffMs = Math.Min(15000, backoffMs * 2);
                    }
                    try
                    {
                        await Task.Delay(backoffMs, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                // D4-P1-5：按句柄实例级归属与幂等 CancelAndDisposeOnce 释放，彻底消除跨代竞态与句柄泄漏
                if (Interlocked.CompareExchange(ref _socialSseHandle, null, handle) == handle)
                {
                    _subscribedSseKey = string.Empty;
                }
                handle.CancelAndDisposeOnce();
            }
        });
    }

    private void RefreshSpectateAndReplaysAsync()
    {
        _ = Task.Run(async () =>
        {
            var specResp = await NameAuth.GetJsonAsync("/spectate").ConfigureAwait(false);
            var repResp = await NameAuth.GetJsonAsync("/api/replays/me?limit=10").ConfigureAwait(false);

            _pendingUpdates.Enqueue(() =>
            {
                if (_socialSpectateContainer != null)
                {
                    ClearChildren(_socialSpectateContainer);
                    if (specResp.Ok && !string.IsNullOrWhiteSpace(specResp.Body))
                    {
                        try
                        {
                            var arr = JArray.Parse(specResp.Body);
                            if (arr.Count == 0)
                            {
                                _ui.CreateText("Empty", _socialSpectateContainer, "当前暂无进行中的可观战锦标赛。", 12.5f, NativeUguiFactory.ColMuted);
                            }
                            else
                            {
                                int cnt = Math.Min(arr.Count, 6);
                                for (int i = 0; i < cnt; i++)
                                {
                                    if (arr[i] is not JObject so) continue;
                                    string code = (string)(so["WatchCode"] ?? so["Code"] ?? so["watchCode"]) ?? "-";
                                    string name = (string)(so["Name"] ?? so["name"]) ?? code;
                                    int pCount = (so["Players"] as JArray)?.Count ?? 0;

                                    var specRow = _ui.CreateHorizontalRow("SpecRow_" + i, _socialSpectateContainer, spacing: 6f);
                                    var specTxt = _ui.CreateText("Spec_" + i, specRow.transform,
                                        $"• [实时观战] {name}（观战码 {code}）· 活跃选手 {pCount} 人",
                                        12.5f, NativeUguiFactory.ColEmeraldText);
                                    NativeUguiFactory.SetLayout(specTxt.gameObject, flexW: 1f, minH: 24f);

                                    // P0-26：观战入口主动调用 /api/mods/active-bindings?watchCode=... 同步该场观战的自定义 Mod 视觉绑定
                                    string capturedCode = code;
                                    var syncSpecBtn = _ui.CreateButton("SyncSpec_" + i, specRow.transform, "同步观战Mod", 11.5f,
                                        NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
                                        {
                                            SetStatus($"正在同步观战房 {capturedCode} 的自定义 Mod 贴图与文案...", false);
                                            _ = Task.Run(async () =>
                                            {
                                                await ModContentSyncClient.Instance.SyncActiveBindingsAsync(
                                                    watchCode: capturedCode,
                                                    ct: HttpClientHub.ShutdownToken).ConfigureAwait(false);
                                                _pendingUpdates.Enqueue(() =>
                                                {
                                                    SetStatus($"已同步观战房 {capturedCode} 的活跃 Mod 绑定", false);
                                                    ShowToastBanner($"已加载观战房 {capturedCode} Mod 视觉");
                                                });
                                            });
                                        }, padH: 8, padV: 2);
                                    NativeUguiFactory.SetLayout(syncSpecBtn.Root, minW: 96f, prefW: 102f, minH: 24f);
                                }
                            }
                        }
                        catch { }
                    }
                    else
                    {
                        _ui.CreateText("Empty", _socialSpectateContainer, "观战列表暂不可用。", 12.5f, NativeUguiFactory.ColMuted);
                    }
                }

                if (_socialReplaysContainer != null)
                {
                    ClearChildren(_socialReplaysContainer);
                    if (repResp.Ok && !string.IsNullOrWhiteSpace(repResp.Body))
                    {
                        try
                        {
                            var tok = JToken.Parse(repResp.Body);
                            var arr = tok as JArray ?? tok["items"] as JArray ?? tok["replays"] as JArray;
                            if (arr == null || arr.Count == 0)
                            {
                                _ui.CreateText("Empty", _socialReplaysContainer, "暂无历史战报记录。", 12.5f, NativeUguiFactory.ColMuted);
                            }
                            else
                            {
                                string viewerAcc = NameAuth.CurrentAccountId;
                                int cnt = Math.Min(arr.Count, 8);
                                for (int i = 0; i < cnt; i++)
                                {
                                    if (arr[i] is not JObject ro) continue;
                                    string replayId = (string)(ro["id"] ?? ro["Id"] ?? ro["replayId"]) ?? string.Empty;
                                    string p1Acc = (string)(ro["p1AccountId"] ?? ro["P1AccountId"]) ?? string.Empty;
                                    string p2Acc = (string)(ro["p2AccountId"] ?? ro["P2AccountId"]) ?? string.Empty;
                                    string oppAcc = (string)(ro["opponentAccountId"] ?? ro["OpponentAccountId"]) ?? string.Empty;
                                    string p1Name = (string)(ro["p1Username"] ?? ro["P1Username"]) ?? string.Empty;
                                    string p2Name = (string)(ro["p2Username"] ?? ro["P2Username"] ?? ro["opponentName"] ?? ro["OpponentName"]) ?? "对手";
                                    string winAcc = (string)(ro["winnerAccountId"] ?? ro["WinnerAccountId"]) ?? string.Empty;
                                    string winSide = (string)(ro["winnerSide"] ?? ro["WinnerSide"] ?? ro["winner"]) ?? string.Empty;
                                    bool? isDraw = (bool?)(ro["isDraw"] ?? ro["IsDraw"]);
                                    int day = (int?)(ro["day"] ?? ro["Day"]) ?? 1;
                                    string mode = (string)(ro["modeId"] ?? ro["combatType"]) ?? "PVP";

                                    // D6-P1-12：按当前查看账号视角精确判定胜/负/平与对手昵称
                                    var outcome = ReplayOutcomeResolver.ResolvePerspective(
                                        viewerAcc, p1Acc, p2Acc, oppAcc, p1Name, p2Name, winAcc, winSide, isDraw);
                                    Color col = outcome.IsDraw
                                        ? NativeUguiFactory.ColGold
                                        : (outcome.IsWin ? NativeUguiFactory.ColEmeraldText : NativeUguiFactory.ColCream);

                                    var repRow = _ui.CreateHorizontalRow("RepRow_" + i, _socialReplaysContainer, spacing: 6f);
                                    var repTxt = _ui.CreateText("Rep_" + i, repRow.transform,
                                        $"• [第{day}天 {mode}] vs {outcome.OpponentName} · 结果: {outcome.LabelZh}",
                                        12.5f, col);
                                    NativeUguiFactory.SetLayout(repTxt.gameObject, flexW: 1f, minH: 24f);

                                    // P0-26：加载历史战报内的视觉绑定快照（兼容 visualBindings / visualBindingsJson）
                                    if (!string.IsNullOrEmpty(replayId))
                                    {
                                        string capturedId = replayId;
                                        var snapBtn = _ui.CreateButton("RepSnap_" + i, repRow.transform, "载入回放Mod", 11.5f,
                                            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                                            {
                                                LoadReplayVisualBindingsByIdAsync(capturedId);
                                            }, padH: 8, padV: 2);
                                        NativeUguiFactory.SetLayout(snapBtn.Root, minW: 92f, prefW: 98f, minH: 24f);
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
            });
        });
    }

    private void LoadReplayVisualBindingsByIdAsync(string replayId)
    {
        if (string.IsNullOrWhiteSpace(replayId)) return;
        SetStatus($"正在载入历史战报 {replayId} 的自定义 Mod 快照...", false);
        _ = Task.Run(async () =>
        {
            var resp = await NameAuth.GetJsonAsync($"/api/replays/{Uri.EscapeDataString(replayId)}").ConfigureAwait(false);
            bool appliedSnap = false;
            if (resp.Ok && !string.IsNullOrWhiteSpace(resp.Body))
            {
                try
                {
                    var jo = JObject.Parse(resp.Body);
                    JToken snapTok = jo["visualBindings"] ?? jo["VisualBindings"] ?? jo["visualBindingsJson"] ?? jo["VisualBindingsJson"];
                    if (snapTok != null)
                    {
                        await ModContentSyncClient.Instance.ApplyReplayVisualBindingsSnapshotAsync(
                            snapTok, HttpClientHub.ShutdownToken).ConfigureAwait(false);
                        appliedSnap = true;
                    }
                }
                catch { }
            }
            _pendingUpdates.Enqueue(() =>
            {
                if (!resp.Ok)
                {
                    SetStatus("拉取战报详情失败：" + resp.Error, true);
                }
                else
                {
                    SetStatus(appliedSnap ? $"已载入战报 {replayId} 的自定义卡图快照" : $"战报 {replayId} 未包含额外自定义 Mod 绑定", false);
                }
            });
        });
    }

    private void RefreshLeaderboardAsync()
    {
        string key = _activeLeaderboardKey;
        for (int i = 0; i < _leaderboardTabButtons.Count; i++)
        {
            var tb = _leaderboardTabButtons[i];
            StyleSelectableChip(tb.Btn, string.Equals(tb.Key, key, StringComparison.OrdinalIgnoreCase));
        }

        _ = Task.Run(async () =>
        {
            string url = key == "daily:today"
                ? "/api/daily-challenge/today"
                : $"/api/leaderboards/{Uri.EscapeDataString(key)}?limit=15";
            var resp = await NameAuth.GetJsonAsync(url).ConfigureAwait(false);
            _pendingUpdates.Enqueue(() =>
            {
                if (_socialLeaderboardContainer == null) return;
                if (!string.Equals(_activeLeaderboardKey, key, StringComparison.OrdinalIgnoreCase)) return;
                ClearChildren(_socialLeaderboardContainer);
                if (!resp.Ok || string.IsNullOrWhiteSpace(resp.Body))
                {
                    _ui.CreateText("Empty", _socialLeaderboardContainer, "该榜单暂无上榜记录。", 12.5f, NativeUguiFactory.ColMuted);
                    return;
                }
                try
                {
                    var tok = JToken.Parse(resp.Body);

                    // 每日挑战榜：先完整渲染今日配方（日期、种子码、推荐英雄、积分倍率、重置倒计时与当日词条中文名及描述）
                    if (string.Equals(key, "daily:today", StringComparison.OrdinalIgnoreCase) && tok is JObject dailyObj)
                    {
                        var inv = System.Globalization.CultureInfo.InvariantCulture;
                        string dateKey = (string)(dailyObj["dateKey"] ?? dailyObj["DateKey"]) ?? "今日";
                        int masterSeed = (int?)(dailyObj["masterSeed"] ?? dailyObj["MasterSeed"]) ?? 0;
                        string seedCode = (string)(dailyObj["seedCode"] ?? dailyObj["SeedCode"]);
                        string seedText = !string.IsNullOrWhiteSpace(seedCode) ? seedCode.Trim() : (masterSeed != 0 ? $"#{masterSeed}" : "-");
                        string featHero = (string)(dailyObj["featuredHero"] ?? dailyObj["FeaturedHero"]) ?? "";
                        string featHeroZh = string.IsNullOrWhiteSpace(featHero) ? "任意英雄" : FormatHeroZh(featHero);
                        double scoreMult = (double?)(dailyObj["scoreMultiplier"] ?? dailyObj["ScoreMultiplier"]) ?? 1.0;
                        long resetSec = (long?)(dailyObj["resetInSeconds"] ?? dailyObj["secondsUntilReset"]) ?? 0L;

                        var dailyCard = _ui.CreateCard("DailyTodayRecipeBox", _socialLeaderboardContainer,
                            NativeUguiFactory.ColAmberBg, NativeUguiFactory.ColGold, padH: 10, padV: 7, spacing: 3f);
                        _ui.CreateText("DailyHdr", dailyCard.transform,
                            $"今日每日挑战配方（{dateKey}）  |  种子：{seedText}  |  推荐英雄：{featHeroZh}  |  倍率：{scoreMult.ToString("0.##", inv)}x  |  距重置：{FormatCountdownZh(resetSec)}",
                            12.5f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: true);

                        var mutArr = (dailyObj["mutators"] ?? dailyObj["mutatorDetails"]) as JArray;
                        if (mutArr != null && mutArr.Count > 0)
                        {
                            var msb = new StringBuilder(256);
                            msb.Append("当日生效词条：");
                            for (int mi = 0; mi < mutArr.Count; mi++)
                            {
                                if (mutArr[mi] is not JObject mo) continue;
                                string mid = (string)(mo["id"] ?? mo["Id"]) ?? "";
                                var fb = FindMutatorMetadata(mid, _catalog);
                                string mName = (string)(mo["nameZh"] ?? mo["NameZh"]);
                                if (string.IsNullOrWhiteSpace(mName)) mName = fb?.NameZh ?? mid;
                                string mDesc = (string)(mo["descZh"] ?? mo["DescZh"]);
                                if (string.IsNullOrWhiteSpace(mDesc)) mDesc = fb?.DescZh ?? "";
                                double mDelta = (double?)(mo["scoreMultiplierDelta"] ?? mo["ScoreMultiplierDelta"]) ?? fb?.ScoreMultiplierDelta ?? 0.0;
                                bool mPos = (bool?)(mo["isPositive"] ?? mo["IsPositive"]) ?? fb?.IsPositive ?? (mDelta <= 0.0);
                                string tag = mPos ? "<color=#6EE7B7>[正面]</color>" : "<color=#FCA5A5>[负面]</color>";
                                msb.Append($"\n- <color=#FDE68A>{mName}</color> {tag} <color=#FCD34D>[{FormatMutatorScoreDelta(mDelta)}]</color>");
                                if (!string.IsNullOrWhiteSpace(mDesc)) msb.Append($"：{mDesc}");
                            }
                            _ui.CreateText("DailyMuts", dailyCard.transform, msb.ToString(), 12f, NativeUguiFactory.ColCream, wrap: true);
                        }
                    }

                    var arr = tok as JArray ?? tok["items"] as JArray ?? tok["topLeaderboard"] as JArray ?? tok["entries"] as JArray ?? tok["leaderboard"] as JArray;
                    if (arr == null || arr.Count == 0)
                    {
                        _ui.CreateText("Empty", _socialLeaderboardContainer, "当前榜单虚位以待！", 12.5f, NativeUguiFactory.ColMuted);
                        return;
                    }
                    int cnt = Math.Min(arr.Count, 12);
                    for (int i = 0; i < cnt; i++)
                    {
                        if (arr[i] is not JObject eo) continue;
                        string uname = (string)(eo["username"] ?? eo["Username"]) ?? "-";
                        string rawHero = (string)(eo["hero"] ?? eo["Hero"]) ?? "-";
                        string heroZh = string.IsNullOrWhiteSpace(rawHero) || rawHero == "-" ? "-" : FormatHeroZh(rawHero);
                        int score = (int?)(eo["score"] ?? eo["Score"]) ?? 0;
                        int metric = (int?)(eo["primaryMetric"] ?? eo["dayReached"] ?? eo["victories"]) ?? 0;
                        _ui.CreateText("LbRow_" + i, _socialLeaderboardContainer,
                            $"#{i + 1}  {uname}（{heroZh}）— 积分 {score} | 成绩 {metric}",
                            12.5f, i < 3 ? NativeUguiFactory.ColGold : NativeUguiFactory.ColCream);
                    }
                }
                catch { }
            });
        });
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 共享样式辅助与故障诊断导出/云端上报（原性能/减负/军师/闪卡设置已全部归口原版 ESC→设置→大盗扎）
    // ═════════════════════════════════════════════════════════════════════════

    private void StyleSelectableChip(NativeUguiFactory.ButtonHandle btn, bool active)
    {
        if (btn?.Button == null) return;
        NativeUguiFactory.ApplyButtonColors(
            btn.Button,
            active ? NativeUguiFactory.ColGoldBtn : NativeUguiFactory.ColBtnNormal,
            active ? NativeUguiFactory.ColGoldBtnHover : NativeUguiFactory.ColBtnHover);
        if (btn.Border != null) btn.Border.color = active ? NativeUguiFactory.ColGold : NativeUguiFactory.ColGoldDim;
        if (btn.Label != null)
        {
            btn.Label.color = active ? Color.white : NativeUguiFactory.ColCream;
            btn.Label.fontStyle = active ? FontStyles.Bold : FontStyles.Normal;
        }
    }

    private void ExportDiagnosticReportToDisk()
    {
        SetStatus("正在按需采集 GPU/Unity 异常环/BepInEx 尾部报错与服务端诊断快照...", false);
        PcDiagnosticsBundler.ExportBundleToDiskAsync((ok, msg) =>
        {
            SetStatus(msg, !ok);
            ShowToastBanner(ok ? "脱敏 PC 诊断包已导出并复制剪贴板" : msg, isError: !ok);
        });
    }

    private void UploadDiagnosticReportToServer()
    {
        SetStatus("正在打包脱敏 PC 诊断包并手动上报至服务端...", false);
        PcDiagnosticsBundler.UploadBundleReportAsync((ok, msg) =>
        {
            SetStatus(msg, !ok);
            ShowToastBanner(msg, isError: !ok);
        });
    }

    private static string FormatLifecycleStateZh(ModLifecycleState state) => state switch
    {
        ModLifecycleState.Enabled => "运行正常",
        ModLifecycleState.Disabled => "已停用",
        ModLifecycleState.Degraded => "安全降级",
        ModLifecycleState.Quarantined => "已熔断隔离",
        ModLifecycleState.Loaded => "已加载",
        _ => "未加载",
    };
}
