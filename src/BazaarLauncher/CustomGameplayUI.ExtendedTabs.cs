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
/// CustomGameplayUI 三大原生级扩展页签与原生 Toast/模式直达同步实现：
///   1. 「自建工坊 &amp; Mod 中心」：服务端已同步 Mod 列表（含《大巴扎编年史》示例包）、一键启停与热重载、
///      全部自定义卡牌/技能/事件目录、14 个本地模块与外部 DLL 热启停/热重载、以及沙盒快捷控制台（仅沙盒局激活）；
///   2. 「多人社交与观战」：公开房/密码房浏览与一键建房/密码加房、房间/世界聊天与系统战况播报（对接 /api/social/* 与 SSE）、
///      实时观战入口与历史战报回放列表（/spectate、/api/replays/me）、模式排行榜查看（/api/leaderboards/*）；
///   3. 「性能与诊断」：实时 FPS / 1% Low / 帧时间 ms / Mono 堆 MB / /api/ping 延迟 ms 读数、三档一键预设、
///      10 项运行时性能优化独立实时开关、模块健康与熔断状态列表及一键导出诊断报告。
/// </summary>
internal sealed partial class CustomGameplayUI
{
    // ── 新增 3 个原生级页签按钮与根容器 ───────────────────────────────────────
    private NativeUguiFactory.ButtonHandle _tabWorkshopBtn;
    private NativeUguiFactory.ButtonHandle _tabSocialBtn;
    private NativeUguiFactory.ButtonHandle _tabPerformanceBtn;

    private GameObject _workshopTabRoot;
    private GameObject _socialTabRoot;
    private GameObject _performanceTabRoot;

    // ── 原生轻提示 Toast 横幅 ──────────────────────────────────────────────────
    private GameObject _toastGo;
    private Image _toastBg;
    private TextMeshProUGUI _toastText;
    private float _toastExpireAt;

    // ── 工坊 & Mod 中心控件引用 ────────────────────────────────────────────────
    private TextMeshProUGUI _workshopSyncSummaryText;
    private Transform _serverModsListContainer;
    private Transform _customContentListContainer;
    private Transform _localModulesListContainer;
    private GameObject _sandboxSectionGo;
    private TMP_InputField _sandboxCardIdInput;
    private TMP_InputField _sandboxGoldInput;
    private TMP_InputField _sandboxHpInput;
    private TextMeshProUGUI _sandboxResultText;
    private Transform _externalModTabsContainer;

    // ── 多人社交与观战控件引用 ──────────────────────────────────────────────────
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

    // ── 体验与性能页签控件引用（速度与跳过 / 视听减负 / 军师 HUD / 性能诊断） ────
    private TextMeshProUGUI _perfLiveHeaderText;
    private TextMeshProUGUI _perfLiveDetailText;
    private Transform _perfModulesHealthContainer;
    private TextMeshProUGUI _qolExcludedHeroesSummaryText;
    private TextMeshProUGUI _advisorOpacityValText;
    private Slider _advisorOpacitySlider;
    private readonly List<Action> _perfToggleRefreshers = new();
    private readonly List<Action> _experienceControlRefreshers = new();

    // ── 对外导航与主大厅 7 模式直达同步接口 ───────────────────────────────────

    internal void OpenPanelOnTab(UiTab tab)
    {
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

    // ── 构建三大全新原生级页签（由 BuildModalPanel 调用） ──────────────────────

    private void BuildExtendedTabs(Transform contentRoot)
    {
        BuildWorkshopAndModCenterTab(contentRoot);
        BuildSocialAndSpectateTab(contentRoot);
        BuildPerformanceAndDiagnosticsTab(contentRoot);
    }

    private void UpdateExtendedTabsVisibility()
    {
        if (_workshopTabRoot != null) _workshopTabRoot.SetActive(_activeTab == UiTab.Workshop);
        if (_socialTabRoot != null) _socialTabRoot.SetActive(_activeTab == UiTab.Social);
        if (_performanceTabRoot != null) _performanceTabRoot.SetActive(_activeTab == UiTab.Performance);

        if (_tabWorkshopBtn != null) StyleTab(_tabWorkshopBtn, _activeTab == UiTab.Workshop);
        if (_tabSocialBtn != null) StyleTab(_tabSocialBtn, _activeTab == UiTab.Social);
        if (_tabPerformanceBtn != null) StyleTab(_tabPerformanceBtn, _activeTab == UiTab.Performance);

        if (_activeTab == UiTab.Workshop) RefreshWorkshopTabUi();
        else if (_activeTab == UiTab.Social) RefreshSocialTabData();
        else if (_activeTab == UiTab.Performance) RefreshPerformanceTabFull();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // 页签 3：自建工坊 & Mod 中心（含沙盒实验室快捷控制台）
    // ═════════════════════════════════════════════════════════════════════════

    private void BuildWorkshopAndModCenterTab(Transform parent)
    {
        _workshopTabRoot = _ui.CreateVerticalGroup("WorkshopTabRoot", parent, spacing: 10f);

        // 0. 服务器切换、接收开关、社区 Mod 下载与本地 Mod 上传
        BuildServerAndCommunitySections(_workshopTabRoot.transform);

        // 1. 顶部 7 模式快速切换卡 + Mod 同步控制栏
        var syncCard = _ui.CreateCard("WorkshopSyncCard", _workshopTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 8f);
        _ui.CreateText("Title", syncCard.transform, "自建工坊 & Mod 扩展中心", 16f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _workshopSyncSummaryText = _ui.CreateText("SyncSummary", syncCard.transform, "同步状态：准备就绪", 13f, NativeUguiFactory.ColCream);

        var actionRow = _ui.CreateHorizontalRow("SyncActions", syncCard.transform, spacing: 8f);
        var btnSyncNow = _ui.CreateButton("BtnSyncMods", actionRow.transform, "立即同步 Mod / PNG / 词典", 13f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
            {
                SetStatus("正在从服务端同步 Mod 清单、PNG 卡图与四层中文词典...", isError: false);
                ModContentSyncClient.Instance.TriggerFullSyncInBackground(forceDownload: true);
                RefreshWorkshopTabUi();
            }, NativeUguiFactory.ColGold);
        NativeUguiFactory.SetLayout(btnSyncNow.Root, minW: 210f, prefW: 225f, minH: 32f);

        var btnServerReload = _ui.CreateButton("BtnServerReload", actionRow.transform, "请求服务端热重载 Mod", 13f,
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
        NativeUguiFactory.SetLayout(btnServerReload.Root, minW: 178f, prefW: 185f, minH: 32f);

        var btnExtReload = _ui.CreateButton("BtnExtReload", actionRow.transform, "热重载本地外部 Mod DLL", 13f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                int n = BazaarLauncherPlugin.Host?.ReloadExternalMods() ?? 0;
                SetStatus($"已完成本地外部 Mod 影子热重载，当前共加载 {n} 个外部扩展", isError: false);
                RefreshWorkshopTabUi();
            }, NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(btnExtReload.Root, minW: 185f, prefW: 195f, minH: 32f);

        // 2. 服务端已同步 Mod 列表（含《大巴扎编年史》示例包）
        var serverModsCard = _ui.CreateCard("ServerModsCard", _workshopTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        _ui.CreateText("Title", serverModsCard.transform, "服务端已同步 Mod 扩展包（支持运行时启停）", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _serverModsListContainer = _ui.CreateVerticalGroup("ServerModsList", serverModsCard.transform, spacing: 5f).transform;

        // 3. 全部已同步自定义卡牌 / 技能 / 事件预览目录
        var contentCard = _ui.CreateCard("CustomContentCard", _workshopTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        _ui.CreateText("Title", contentCard.transform, "自定义卡牌 / 技能 / 奇遇视觉与文案绑定目录", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _customContentListContainer = _ui.CreateVerticalGroup("CustomContentList", contentCard.transform, spacing: 4f).transform;

        // 4. 沙盒实验室快捷控制台（仅在沙盒局激活，非沙盒局清晰标灰提示）
        _sandboxSectionGo = _ui.CreateCard("SandboxConsoleCard", _workshopTabRoot.transform, NativeUguiFactory.ColAmberBg, NativeUguiFactory.ColGold, padH: 14, padV: 10, spacing: 8f);
        _ui.CreateText("Title", _sandboxSectionGo.transform, "沙盒实验室快捷控制台（仅沙盒局激活 · 严格三禁隔离不污染榜单/镜像）", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);

        var sbRow1 = _ui.CreateHorizontalRow("SandboxGrantRow", _sandboxSectionGo.transform, spacing: 8f);
        _sandboxCardIdInput = _ui.CreateInputField("SandboxCardId", sbRow1.transform, "输入卡牌 ID、短 ID 或中文名...", "", fontSize: 13.5f, charLimit: 80);
        NativeUguiFactory.SetLayout(_sandboxCardIdInput.gameObject, minW: 240f, flexW: 1f, minH: 30f, prefH: 30f);

        var btnGrantCard = _ui.CreateButton("BtnGrantCard", sbRow1.transform, "发到手牌 (黄金)", 13f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
            {
                string cid = _sandboxCardIdInput?.text?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(cid))
                {
                    SetStatus("请先输入要发放的卡牌 ID、短 ID 或中文名", true);
                    ShowToastBanner("请先输入要发放的卡牌 ID、短 ID 或中文名", isError: true);
                    return;
                }
                SendSandboxApi("/api/sandbox/grant-card", new { templateId = cid, tier = "Gold", section = "Hand" }, "已发放测试卡牌");
            }, NativeUguiFactory.ColGold);
        NativeUguiFactory.SetLayout(btnGrantCard.Root, minW: 140f, prefW: 150f, minH: 30f);

        var sbRow2 = _ui.CreateHorizontalRow("SandboxStatsRow", _sandboxSectionGo.transform, spacing: 8f);
        _sandboxGoldInput = _ui.CreateInputField("SandboxGold", sbRow2.transform, "金币", "999", fontSize: 13.5f, charLimit: 6, contentType: TMP_InputField.ContentType.IntegerNumber);
        NativeUguiFactory.SetLayout(_sandboxGoldInput.gameObject, minW: 84f, prefW: 90f, minH: 30f, prefH: 30f);
        _sandboxHpInput = _ui.CreateInputField("SandboxHp", sbRow2.transform, "最大生命", "2000", fontSize: 13.5f, charLimit: 6, contentType: TMP_InputField.ContentType.IntegerNumber);
        NativeUguiFactory.SetLayout(_sandboxHpInput.gameObject, minW: 94f, prefW: 100f, minH: 30f, prefH: 30f);

        var btnApplyStats = _ui.CreateButton("BtnSandboxStats", sbRow2.transform, "应用数值并全解锁手牌槽", 13f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                int gold = int.TryParse(_sandboxGoldInput?.text, out int g) ? g : 999;
                int hp = int.TryParse(_sandboxHpInput?.text, out int h) ? h : 2000;
                SendSandboxApi("/api/sandbox/set-stats", new { gold, healthMax = hp, prestige = 99, unlockAllSlots = true }, "沙盒数值已生效");
            }, NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(btnApplyStats.Root, minW: 185f, prefW: 195f, minH: 30f);

        var btnMirrorTest = _ui.CreateButton("BtnSandboxMirror", sbRow2.transform, "自镜像测试战斗", 13f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
            {
                SendSandboxApi("/api/sandbox/test-combat", new { opponentSource = "self_mirror" }, "沙盒自镜像战斗推演完成");
            }, NativeUguiFactory.ColGold);
        NativeUguiFactory.SetLayout(btnMirrorTest.Root, minW: 140f, prefW: 150f, minH: 30f);

        // v4：把沙盒里搭好的盘面存成对手剧本的某一天
        var sbRow3 = _ui.CreateHorizontalRow("SandboxLineupRow", _sandboxSectionGo.transform, spacing: 8f);
        var btnToLineup = _ui.CreateButton("BtnSandboxToLineup", sbRow3.transform, "把当前盘面存成方案某天的对手", 13f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, SpOpenCaptureSandboxPopup, NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(btnToLineup.Root, minW: 230f, prefW: 240f, minH: 30f);
        var lineupTip = _ui.CreateText("Tip", sbRow3.transform, "在沙盒里搭好一套阵容存进方案，正常对局就能在那一天遇到它。", 12f, NativeUguiFactory.ColMuted);
        NativeUguiFactory.SetLayout(lineupTip.gameObject, flexW: 1f, minH: 30f);

        _sandboxResultText = _ui.CreateText("SandboxResult", _sandboxSectionGo.transform, "提示：请先在主大厅切换至「沙盒实验室」模式进入对局后使用。", 12.5f, NativeUguiFactory.ColCream);

        // 5. 本地 14 个内置模块 + 第三方扩展开关列表
        var localModsCard = _ui.CreateCard("LocalModulesCard", _workshopTabRoot.transform, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        _ui.CreateText("Title", localModsCard.transform, "本地 BazaarModKit 模块与外部扩展启停控制", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _localModulesListContainer = _ui.CreateVerticalGroup("LocalModulesList", localModsCard.transform, spacing: 4f).transform;

        // 6. 第三方 Mod 扩展自定义 UI 挂载区
        var extContainer = _ui.CreateCard("ExternalModTabsCard", _workshopTabRoot.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 8, spacing: 6f);
        _ui.CreateText("Title", extContainer.transform, "第三方 Mod 扩展自定义工作区（INativeUiHost.RegisterWorkshopTab）", 13.5f, NativeUguiFactory.ColMuted);
        _externalModTabsContainer = _ui.CreateVerticalGroup("ExtTabsHost", extContainer.transform, spacing: 4f).transform;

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

        RefreshServerAndCommunityUi();

        var sync = ModContentSyncClient.Instance;
        int boundVisuals = CustomContentVisualModule.Instance?.GetRegisteredBindingCount() ?? 0;
        int l10nEntries = LocalizationOverlayModule.Instance?.OverlayEntryCount ?? 0;
        if (_workshopSyncSummaryText != null)
        {
            _workshopSyncSummaryText.text =
                $"{sync.LastSyncSummary} | 生效卡图覆盖: {boundVisuals} 条 | 外挂四层词典: {l10nEntries} 条（rev={LocalizationOverlayModule.Instance?.OverlayRevision ?? "-"}）";
        }

        // 刷新服务端 Mod 列表
        if (_serverModsListContainer != null)
        {
            ClearChildren(_serverModsListContainer);
            var serverMods = sync.GetServerModsSnapshot();
            if (serverMods.Count == 0)
            {
                _ui.CreateText("Empty", _serverModsListContainer, "暂未检测到服务端 Mod 扩展包（可点击上方「立即同步」或确认服务端已启用 mods/ 目录）。", 13f, NativeUguiFactory.ColMuted);
            }
            else
            {
                foreach (var m in serverMods)
                {
                    var captured = m;
                    var row = _ui.CreateHorizontalRow("SrvMod_" + captured.Id, _serverModsListContainer, spacing: 8f);
                    string badge = captured.Enabled ? "[已启用]" : "[已停用]";
                    var info = _ui.CreateText(
                        "Info",
                        row.transform,
                        $"{badge} {captured.Name} v{captured.Version}（{captured.Id}）· 卡牌 {captured.CustomCardCount} / 事件 {captured.CustomEventCount} / 贴图 {captured.AssetCount}",
                        13f,
                        captured.Enabled ? NativeUguiFactory.ColEmeraldText : NativeUguiFactory.ColMuted,
                        wrap: true);
                    NativeUguiFactory.SetLayout(info.gameObject, flexW: 1f, minH: 26f);

                    var toggleBtn = _ui.CreateButton("Toggle", row.transform, captured.Enabled ? "停用" : "启用", 12.5f,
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
                                    await ModContentSyncClient.Instance.SyncAllAsync(false, HttpClientHub.ShutdownToken).ConfigureAwait(false);
                                }
                                _pendingUpdates.Enqueue(() =>
                                {
                                    SetStatus(resp.Ok ? $"已切换 Mod「{captured.Name}」状态" : "切换 Mod 状态失败：" + resp.Error, !resp.Ok);
                                    RefreshWorkshopTabUi();
                                });
                            });
                        }, padH: 8, padV: 2);
                    NativeUguiFactory.SetLayout(toggleBtn.Root, minW: 72f, prefW: 76f, minH: 26f);
                }
            }
        }

        // 刷新自定义内容目录（最多展示前 24 项避免滚动卡顿）
        if (_customContentListContainer != null)
        {
            ClearChildren(_customContentListContainer);
            var contents = sync.GetCustomContentsSnapshot();
            if (contents.Count == 0)
            {
                _ui.CreateText("Empty", _customContentListContainer, "当前无自定义卡牌/技能/事件绑定条目。", 12.5f, NativeUguiFactory.ColMuted);
            }
            else
            {
                int show = Math.Min(contents.Count, 24);
                for (int i = 0; i < show; i++)
                {
                    var captured = contents[i];
                    string artMark = string.IsNullOrEmpty(captured.LocalArtPath) ? "原版底座图" : "自定义PNG已缓存";
                    var itemRow = _ui.CreateHorizontalRow("Item_" + i, _customContentListContainer, spacing: 6f);
                    var itemLbl = _ui.CreateText(
                        "Lbl",
                        itemRow.transform,
                        $"• [{TranslateCardTypeZh(captured.CardType)}/{TranslateSizeZh(captured.Size)}] {captured.NameZh}（{captured.CustomId}）— {artMark} {Truncate(captured.DescZh, 32)}",
                        12.5f,
                        NativeUguiFactory.ColCream);
                    NativeUguiFactory.SetLayout(itemLbl.gameObject, flexW: 1f, minH: 24f);

                    bool canGrant = string.Equals(captured.CardType, "Item", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(captured.CardType, "Skill", StringComparison.OrdinalIgnoreCase);
                    if (canGrant)
                    {
                        var fillBtn = _ui.CreateButton("BtnFill", itemRow.transform, "填入沙盒", 11.5f,
                            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                            {
                                if (_sandboxCardIdInput != null) _sandboxCardIdInput.text = captured.CustomId;
                                ShowToastBanner($"已填入沙盒输入框：{captured.NameZh}");
                            }, NativeUguiFactory.ColGoldDim, padH: 6, padV: 2);
                        NativeUguiFactory.SetLayout(fillBtn.Root, minW: 68f, prefW: 72f, minH: 24f);

                        var grantBtn = _ui.CreateButton("BtnGrant", itemRow.transform, "发到手牌", 11.5f,
                            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
                            {
                                if (_sandboxCardIdInput != null) _sandboxCardIdInput.text = captured.CustomId;
                                SendSandboxApi("/api/sandbox/grant-card",
                                    new { templateId = captured.CustomId, tier = "Gold", section = "Hand" },
                                    $"已发放 {captured.NameZh}");
                            }, NativeUguiFactory.ColGold, padH: 6, padV: 2);
                        NativeUguiFactory.SetLayout(grantBtn.Root, minW: 68f, prefW: 72f, minH: 24f);
                    }
                }
                if (contents.Count > show)
                {
                    _ui.CreateText("More", _customContentListContainer, $"...共 {contents.Count} 项自定义内容", 12f, NativeUguiFactory.ColMuted);
                }
            }
        }

        // 沙盒控制台仅在沙盒局激活交互提示
        bool isSandboxActive = string.Equals(_normalRules?.SpecialModeId, "SandboxLab", StringComparison.OrdinalIgnoreCase)
            && GameInspector.IsActiveInRunState(GameInspector.GetActiveSceneName(), GameInspector.GetAppStateName());
        if (_sandboxResultText != null && !isSandboxActive)
        {
            _sandboxResultText.text = "当前非沙盒对局（沙盒发卡/调数值仅在「沙盒实验室」对局中激活，确保标准对局与榜单绝对纯净）。";
        }

        // 刷新本地模块开关表
        if (_localModulesListContainer != null)
        {
            ClearChildren(_localModulesListContainer);
            var snaps = BazaarLauncherPlugin.Host?.GetHealthSnapshots() ?? Array.Empty<ModHealthSnapshot>();
            foreach (var s in snaps)
            {
                var captured = s;
                var row = _ui.CreateHorizontalRow("Mod_" + captured.ModId, _localModulesListContainer, spacing: 6f);
                string stateZh = FormatLifecycleStateZh(captured.State);
                Color col = captured.State == ModLifecycleState.Enabled ? NativeUguiFactory.ColEmeraldText
                    : captured.State == ModLifecycleState.Quarantined ? NativeUguiFactory.ColErrorText
                    : captured.State == ModLifecycleState.Degraded ? NativeUguiFactory.ColGold
                    : NativeUguiFactory.ColMuted;

                var lbl = _ui.CreateText(
                    "Lbl",
                    row.transform,
                    $"[{captured.Category}] {captured.Name} — {stateZh}（耗时 {captured.LoadDurationMs:0.0}ms，补丁 {captured.PatchSucceeded}/{captured.PatchAttempted}）",
                    12.5f,
                    col);
                NativeUguiFactory.SetLayout(lbl.gameObject, flexW: 1f, minH: 24f);

                if (captured.SupportsHotReload)
                {
                    var btn = _ui.CreateButton("Btn", row.transform, captured.Enabled ? "关闭" : "开启", 12f,
                        captured.Enabled ? NativeUguiFactory.ColBtnNormal : NativeUguiFactory.ColGoldBtn,
                        NativeUguiFactory.ColBtnHover, Color.white, () =>
                        {
                            BazaarLauncherPlugin.Host?.SetModuleEnabled(captured.ModId, !captured.Enabled);
                            RefreshWorkshopTabUi();
                        }, padH: 6, padV: 2);
                    NativeUguiFactory.SetLayout(btn.Root, minW: 62f, prefW: 64f, minH: 24f);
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

    // ═════════════════════════════════════════════════════════════════════════
    // 页签 4：多人社交与观战（房间浏览、密码建房/加房、实时聊天与播报、观战回放、排行榜）
    // ═════════════════════════════════════════════════════════════════════════

    private void BuildSocialAndSpectateTab(Transform parent)
    {
        _socialTabRoot = _ui.CreateVerticalGroup("SocialTabRoot", parent, spacing: 10f);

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
    // 页签 5：体验与性能（4 张暗金卡片：速度与跳过 · 视听减负 · 局内军师 HUD · 底层性能遥测诊断）
    // ═════════════════════════════════════════════════════════════════════════

    private void BuildPerformanceAndDiagnosticsTab(Transform parent)
    {
        if (_tabPerformanceBtn?.Label != null)
        {
            _tabPerformanceBtn.Label.text = "体验与性能";
        }

        _performanceTabRoot = _ui.CreateVerticalGroup("PerformanceTabRoot", parent, spacing: 10f);
        _perfToggleRefreshers.Clear();
        _experienceControlRefreshers.Clear();

        // ── 卡片 1：速度与跳过（战斗倍速记忆 + 局外非战斗精细过场加速） ─────────
        BuildQoLSpeedCard(_performanceTabRoot.transform);

        // ── 卡片 2：视听减负（8 项独立可控、实时热生效开关） ───────────────────
        BuildQoLAudioVisualCard(_performanceTabRoot.transform);

        // ── 卡片 3：局内军师 HUD 设置（全量 BepInEx 配置热绑定，供 Wave 2 读取） ──
        BuildAdvisorHudConfigCard(_performanceTabRoot.transform);

        // ── 侧边浮窗停靠与贴边收纳设置（极窄半露耳标 · 自由拖动吸边 · 零遮挡） ──
        BuildHudDockConfigCard(_performanceTabRoot.transform);

        // ── 卡片 4：底层性能遥测、10 项引擎优化与模块健康诊断 ──────────────────
        BuildLegacyPerformanceAndDiagnosticsCard(_performanceTabRoot.transform);

        _performanceTabRoot.SetActive(false);
    }

    private void BuildQoLSpeedCard(Transform parent)
    {
        var speedCard = _ui.CreateCard("QoLSpeedCard", parent, NativeUguiFactory.ColAmberBg, NativeUguiFactory.ColGold, padH: 14, padV: 10, spacing: 7f);
        _ui.CreateText("Title", speedCard.transform, "卡片 1 · 速度与跳过（智能加速 · 交互底座恒 1× · 零罚站）", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _ui.CreateText("Sub", speedCard.transform,
            "战斗内支持倍速芯片自动记忆并联动加速胜负横幅；局外仅在发牌/揭幕/过场/新的一天演出期间提速，商店/选事件/拖拽/Tooltip/Picker 交互恒 1×。",
            12.2f, NativeUguiFactory.ColCream);

        // 1) 战斗倍速记忆分段选择
        var combatSpdRow = _ui.CreateHorizontalRow("CombatSpeedRow", speedCard.transform, spacing: 6f);
        var combatLbl = _ui.CreateText("Lbl", combatSpdRow.transform, "战斗倍速记忆：", 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(combatLbl.gameObject, minW: 112f, prefW: 118f, minH: 28f);

        (int Val, string Text)[] combatSpeedOpts =
        {
            (0, "每次重置"),
            (1, "记住 1×"),
            (2, "记住 2×"),
            (3, "记住 3×"),
            (5, "记住 5×"),
        };
        for (int i = 0; i < combatSpeedOpts.Length; i++)
        {
            var opt = combatSpeedOpts[i];
            var btn = _ui.CreateButton("RemSpd_" + opt.Val, combatSpdRow.transform, opt.Text, 12.5f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    CombatPatch.SetRememberedCombatSpeed(opt.Val);
                    SetStatus(opt.Val == 0 ? "战斗倍速已设为「每次重置」（保留首战默认 3× 规则）" : $"已开启战斗倍速记忆：{opt.Val}×（点战斗芯片将自动更新）", false);
                    RefreshExperienceControlsUi();
                }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(btn.Root, minW: 78f, prefW: 86f, minH: 28f);
            _experienceControlRefreshers.Add(() => StyleSelectableChip(btn, CombatPatch.GetRememberedCombatSpeed() == opt.Val));
        }

        // 兼容首战 3x 加速开关
        AddSimpleConfigToggle(
            speedCard.transform,
            "首场战斗（Day 1）自动开启 3× 加速（与记住战斗倍速兼容，记得先设「每次重置」生效）",
            () => BazaarLauncherPlugin.FastForwardFirstFight?.Value ?? true,
            val =>
            {
                if (BazaarLauncherPlugin.FastForwardUserExplicitlySet != null) BazaarLauncherPlugin.FastForwardUserExplicitlySet.Value = true;
                if (BazaarLauncherPlugin.FastForwardFirstFight != null)
                {
                    BazaarLauncherPlugin.FastForwardFirstFight.Value = val;
                    try { BazaarLauncherPlugin.FastForwardFirstFight.ConfigFile?.Save(); } catch { }
                }
            });

        // 2) 局外非战斗过场精细加速分段选择
        var outSpdRow = _ui.CreateHorizontalRow("OutOfCombatSpeedRow", speedCard.transform, spacing: 6f);
        var outLbl = _ui.CreateText("Lbl", outSpdRow.transform, "局外过场加速：", 13.5f, NativeUguiFactory.ColGold, FontStyles.Bold, wrap: false);
        NativeUguiFactory.SetLayout(outLbl.gameObject, minW: 112f, prefW: 118f, minH: 28f);

        (int Val, string Text)[] outSpeedOpts =
        {
            (1, "1× 原速"),
            (2, "2× 轻快"),
            (4, "4× 疾速"),
            (6, "6× 极速"),
        };
        for (int i = 0; i < outSpeedOpts.Length; i++)
        {
            var opt = outSpeedOpts[i];
            var btn = _ui.CreateButton("OutSpd_" + opt.Val, outSpdRow.transform, opt.Text, 12.5f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    if (BazaarLauncherPlugin.OutOfCombatSpeedMultiplier != null)
                    {
                        BazaarLauncherPlugin.OutOfCombatSpeedMultiplier.Value = opt.Val;
                        try { BazaarLauncherPlugin.OutOfCombatSpeedMultiplier.ConfigFile?.Save(); } catch { }
                    }
                    QoLConvenienceModule.Instance?.ApplyHotSettingsOnMainThread();
                    SetStatus($"局外非战斗过场加速已切换为 {opt.Text}（实时生效）", false);
                    RefreshExperienceControlsUi();
                }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(btn.Root, minW: 86f, prefW: 94f, minH: 28f);
            _experienceControlRefreshers.Add(() => StyleSelectableChip(btn, TimeScaleScopeManager.GetConfiguredOutOfCombatSpeed() == opt.Val));
        }
    }

    private void BuildQoLAudioVisualCard(Transform parent)
    {
        var qolCard = _ui.CreateCard("QoLAudioVisualCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 5f);
        var headerRow = _ui.CreateHorizontalRow("Header", qolCard.transform, spacing: 8f);
        var title = _ui.CreateText("Title", headerRow.transform, "卡片 2 · 视听减负套件（8 项独立可控 · 实时热生效）", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(title.gameObject, flexW: 1f, minH: 26f);

        var btnAllOn = _ui.CreateButton("QoLAllOn", headerRow.transform, "全部开启", 12f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () => SetAllQoLToggles(true), NativeUguiFactory.ColGold, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnAllOn.Root, minW: 78f, prefW: 84f, minH: 26f);

        var btnAllOff = _ui.CreateButton("QoLAllOff", headerRow.transform, "全部关闭", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () => SetAllQoLToggles(false), NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnAllOff.Root, minW: 78f, prefW: 84f, minH: 26f);

        AddQoLToggle(qolCard.transform, "[1] PvE 战后自动跳过（仅 PvE 非终局；主动点回放/战后详情立刻取消当次跳过）", () => BazaarLauncherPlugin.AutoSkipPvePostCombat);
        AddQoLToggle(qolCard.transform, "[2] STFU 屏蔽闲置语音（精准拦截英雄/商人发呆闲聊播报）", () => BazaarLauncherPlugin.MuteIdleVoice);
        AddQoLToggle(qolCard.transform, "[3] 十天票去白闪（仅跳过微缩世界跃迁刺眼白闪，不影响其他必要转场）", () => BazaarLauncherPlugin.SkipTinyWorldFlash);
        AddQoLToggle(qolCard.transform, "[4] 跳过 PvP VS 过场动画（极速进入战斗发牌就绪）", () => BazaarLauncherPlugin.SkipPvpVsIntro);
        AddQoLToggle(qolCard.transform, "[5] 移除棋盘发牌与揭幕冗余特效（卡牌与棋盘即刻清晰可见，零遮罩残留）", () => BazaarLauncherPlugin.SkipBoardRevealEffect);
        AddQoLToggle(qolCard.transform, "[6] 极速开箱体验（8x快进开箱与重复动画、自动拉杆、一键十连与全开汇总，关闭即还原原版）", () => BazaarLauncherPlugin.FastChestOpening);
        AddQoLToggle(qolCard.transform, "[7] 局内快捷投降入口（右下角低调暗金按钮 + ESC 栏，必须二次确认防误触）", () => BazaarLauncherPlugin.QuickSurrenderButton);
        AddQoLToggle(qolCard.transform, "[8] 主大厅随机英雄右键/角标排除（同步服务端 ExcludedRandomHeroes）", () => BazaarLauncherPlugin.HeroRandomExclude);

        // 随机英雄排除名单摘要与清空行
        var exclRow = _ui.CreateHorizontalRow("ExcludedHeroRow", qolCard.transform, spacing: 8f);
        _qolExcludedHeroesSummaryText = _ui.CreateText("ExclSummary", exclRow.transform, "当前随机英雄排除名单：无", 12.2f, NativeUguiFactory.ColMuted, wrap: true);
        NativeUguiFactory.SetLayout(_qolExcludedHeroesSummaryText.gameObject, flexW: 1f, minH: 24f);

        var btnClearExcl = _ui.CreateButton("BtnClearExcl", exclRow.transform, "清空排除名单", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, ClearExcludedRandomHeroes, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnClearExcl.Root, minW: 96f, prefW: 104f, minH: 24f);
    }

    private void BuildAdvisorHudConfigCard(Transform parent)
    {
        var advCard = _ui.CreateCard("AdvisorHudConfigCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        var hdr = _ui.CreateHorizontalRow("Header", advCard.transform, spacing: 8f);
        var title = _ui.CreateText("Title", hdr.transform, "卡片 3 · 局内军师 HUD 设置（全量参数热绑定 · 实时保存）", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(title.gameObject, flexW: 1f, minH: 26f);

        var btnResetPos = _ui.CreateButton("BtnResetAdvisorPos", hdr.transform, "重置全部拖拽偏移", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
            {
                BazaarLauncherPlugin.ResetAdvisorHudOffsets();
                SetStatus("已重置局内军师 HUD 的野怪徽标、背包摘要与曲线面板拖拽偏移", false);
                ShowToastBanner("军师 HUD 拖拽位置已复位至默认安全区");
            }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnResetPos.Root, minW: 124f, prefW: 134f, minH: 26f);

        AddAdvisorToggle(advCard.transform, "启用局内军师 HUD 总开关（总控以下全部模块）", () => BazaarLauncherPlugin.AdvisorHudEnabled);
        AddAdvisorToggle(advCard.transform, "野怪三选一战前胜率徽标（支持 + 追加采样、开背包自动淡出与战后冻结回顾）", () => BazaarLauncherPlugin.AdvisorShowMonsterWinRate);
        AddAdvisorToggle(advCard.transform, "背包关闭实时摘要条（装配线拆解 / 加密货币估值 / 持有任务 / 包裹商人高亮）", () => BazaarLauncherPlugin.AdvisorShowStashDigest);
        AddAdvisorToggle(advCard.transform, "左侧暗金伤害/防御曲线与斩杀交点面板", () => BazaarLauncherPlugin.AdvisorShowCurvePanel);
        AddAdvisorToggle(advCard.transform, "悬停商店/技能/融合/附魔/事件候选时叠加第 4 条紫红预览曲线", () => BazaarLauncherPlugin.AdvisorShowHoverPreviewCurve);
        AddAdvisorToggle(advCard.transform, "原生卡牌 Tooltip 尾部追加 0-X 秒实战触发次数与主要联动链", () => BazaarLauncherPlugin.AdvisorShowTooltipTriggerChain);
        AddAdvisorToggle(advCard.transform, "伤害/防御曲线纵轴默认使用对数刻度（Log）", () => BazaarLauncherPlugin.AdvisorCurveLogScale);

        // 快捷键选择行
        var hkRow = _ui.CreateHorizontalRow("AdvisorHotkeyRow", advCard.transform, spacing: 6f);
        var hkLbl = _ui.CreateText("Lbl", hkRow.transform, "曲线面板快捷键：", 13f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(hkLbl.gameObject, minW: 118f, prefW: 124f, minH: 26f);
        (string Key, string Label)[] hotkeys = { ("F6", "F6 (默认)"), ("F7", "F7"), ("Tab", "Tab"), ("None", "禁用") };
        for (int i = 0; i < hotkeys.Length; i++)
        {
            var hk = hotkeys[i];
            var btn = _ui.CreateButton("AdvHk_" + hk.Key, hkRow.transform, hk.Label, 12f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    if (BazaarLauncherPlugin.AdvisorToggleHotkey != null)
                    {
                        BazaarLauncherPlugin.AdvisorToggleHotkey.Value = hk.Key;
                        BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
                    }
                    RefreshExperienceControlsUi();
                }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(btn.Root, minW: 72f, prefW: 82f, minH: 26f);
            _experienceControlRefreshers.Add(() =>
                StyleSelectableChip(btn, string.Equals(BazaarLauncherPlugin.AdvisorToggleHotkey?.Value ?? "F6", hk.Key, StringComparison.OrdinalIgnoreCase)));
        }

        // 字号档位与统计窗口行
        var fontRow = _ui.CreateHorizontalRow("AdvisorFontRow", advCard.transform, spacing: 6f);
        var fontLbl = _ui.CreateText("Lbl", fontRow.transform, "HUD 字号档位：", 13f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(fontLbl.gameObject, minW: 118f, prefW: 124f, minH: 26f);
        (int Mode, string Label)[] fontModes = { (0, "紧凑小字"), (1, "标准 (默认)"), (2, "大字清晰") };
        for (int i = 0; i < fontModes.Length; i++)
        {
            var fm = fontModes[i];
            var btn = _ui.CreateButton("AdvFont_" + fm.Mode, fontRow.transform, fm.Label, 12f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    if (BazaarLauncherPlugin.AdvisorFontSizeMode != null)
                    {
                        BazaarLauncherPlugin.AdvisorFontSizeMode.Value = fm.Mode;
                        BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
                    }
                    RefreshExperienceControlsUi();
                }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(btn.Root, minW: 84f, prefW: 92f, minH: 26f);
            _experienceControlRefreshers.Add(() => StyleSelectableChip(btn, (BazaarLauncherPlugin.AdvisorFontSizeMode?.Value ?? 1) == fm.Mode));
        }

        var winRow = _ui.CreateHorizontalRow("AdvisorWinRow", advCard.transform, spacing: 6f);
        var winLbl = _ui.CreateText("Lbl", winRow.transform, "默认观察时间窗：", 13f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(winLbl.gameObject, minW: 118f, prefW: 124f, minH: 26f);
        int[] winSecs = { 15, 30, 45, 60 };
        for (int i = 0; i < winSecs.Length; i++)
        {
            int sec = winSecs[i];
            var btn = _ui.CreateButton("AdvWin_" + sec, winRow.transform, $"{sec} 秒", 12f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    if (BazaarLauncherPlugin.AdvisorCurveWindowSeconds != null)
                    {
                        BazaarLauncherPlugin.AdvisorCurveWindowSeconds.Value = sec;
                        BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
                    }
                    RefreshExperienceControlsUi();
                }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(btn.Root, minW: 66f, prefW: 72f, minH: 26f);
            _experienceControlRefreshers.Add(() => StyleSelectableChip(btn, (BazaarLauncherPlugin.AdvisorCurveWindowSeconds?.Value ?? 30) == sec));
        }

        // 不透明度滑条（30% - 100%）
        var opRow = _ui.CreateHorizontalRow("AdvisorOpacityRow", advCard.transform, spacing: 8f);
        var opLbl = _ui.CreateText("Lbl", opRow.transform, "面板背景不透明度：", 13f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(opLbl.gameObject, minW: 118f, prefW: 124f, minH: 26f);

        float initOpacity = Mathf.Clamp(BazaarLauncherPlugin.AdvisorPanelOpacity?.Value ?? 0.90f, 0.30f, 1.00f);
        _advisorOpacitySlider = _ui.CreateSlider("AdvisorOpacitySlider", opRow.transform, 0.30f, 1.00f, initOpacity, val =>
        {
            float clamped = Mathf.Clamp(val, 0.30f, 1.00f);
            if (BazaarLauncherPlugin.AdvisorPanelOpacity != null)
            {
                BazaarLauncherPlugin.AdvisorPanelOpacity.Value = clamped;
                BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
            }
            if (_advisorOpacityValText != null) _advisorOpacityValText.text = $"{Mathf.RoundToInt(clamped * 100f)}%";
        });
        NativeUguiFactory.SetLayout(_advisorOpacitySlider.gameObject, minW: 180f, flexW: 1f, minH: 24f, prefH: 24f);

        _advisorOpacityValText = _ui.CreateText("Val", opRow.transform, $"{Mathf.RoundToInt(initOpacity * 100f)}%", 13f, NativeUguiFactory.ColGold, FontStyles.Bold, TextAlignmentOptions.MidlineRight, wrap: false);
        NativeUguiFactory.SetLayout(_advisorOpacityValText.gameObject, minW: 48f, prefW: 52f, minH: 26f);

        _experienceControlRefreshers.Add(() =>
        {
            float cur = Mathf.Clamp(BazaarLauncherPlugin.AdvisorPanelOpacity?.Value ?? 0.90f, 0.30f, 1.00f);
            _advisorOpacitySlider?.SetValueWithoutNotify(cur);
            if (_advisorOpacityValText != null) _advisorOpacityValText.text = $"{Mathf.RoundToInt(cur * 100f)}%";
        });
    }

    private void BuildHudDockConfigCard(Transform parent)
    {
        var dockCard = _ui.CreateCard("HudDockConfigCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 6f);
        var hdr = _ui.CreateHorizontalRow("Header", dockCard.transform, spacing: 8f);
        var title = _ui.CreateText("Title", hdr.transform, "侧边规则浮窗 · 贴边收纳设置（自由拖动吸边 · 右键快速切换）", 15f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(title.gameObject, flexW: 1f, minH: 26f);

        var btnResetDock = _ui.CreateButton("BtnResetHudDock", hdr.transform, "复位右侧默认", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
            {
                ResetHudDockPosition();
                SetStatus("侧边浮窗已复位至屏幕右侧默认位置（主菜单展开 / 局内 F8 贴边常驻入口）", false);
                RefreshExperienceControlsUi();
                ShowToastBanner("侧边浮窗已复位至右侧默认位置");
            }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnResetDock.Root, minW: 106f, prefW: 116f, minH: 26f);

        _ui.CreateText("Desc", dockCard.transform,
            "收起态在屏幕边缘清晰展示 46×98「F8 菜单」暗金常驻按钮（绝不遮挡卡牌/商店/金币/设置）；左键点击或向内划出即可展开规则卡，再次点击打开 F8 控制台，拖动可自由吸边。",
            12.2f, NativeUguiFactory.ColCream);

        var sideRow = _ui.CreateHorizontalRow("DockSideRow", dockCard.transform, spacing: 6f);
        var sideLbl = _ui.CreateText("Lbl", sideRow.transform, "默认停靠边：", 13f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(sideLbl.gameObject, minW: 112f, prefW: 118f, minH: 26f);

        var btnLeft = _ui.CreateButton("DockSideLeft", sideRow.transform, "贴屏幕左侧", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                SetHudDockSide(dockLeft: true);
                RefreshExperienceControlsUi();
            }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnLeft.Root, minW: 92f, prefW: 98f, minH: 26f);
        _experienceControlRefreshers.Add(() => StyleSelectableChip(btnLeft, IsHudDockedLeft()));

        var btnRight = _ui.CreateButton("DockSideRight", sideRow.transform, "贴屏幕右侧 (默认)", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                SetHudDockSide(dockLeft: false);
                RefreshExperienceControlsUi();
            }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnRight.Root, minW: 124f, prefW: 132f, minH: 26f);
        _experienceControlRefreshers.Add(() => StyleSelectableChip(btnRight, !IsHudDockedLeft()));

        var stateRow = _ui.CreateHorizontalRow("DockStateRow", dockCard.transform, spacing: 6f);
        var stateLbl = _ui.CreateText("Lbl", stateRow.transform, "当前形态：", 13f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(stateLbl.gameObject, minW: 112f, prefW: 118f, minH: 26f);

        var btnTuck = _ui.CreateButton("DockTuckNow", stateRow.transform, "F8 贴边按钮", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                SetHudDockCollapsed(IsActiveHudContextInRun(), collapsed: true, persist: true);
                RefreshExperienceControlsUi();
            }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnTuck.Root, minW: 108f, prefW: 116f, minH: 26f);
        _experienceControlRefreshers.Add(() => StyleSelectableChip(btnTuck, IsEffectiveHudDockCollapsed(IsActiveHudContextInRun())));

        var btnExpand = _ui.CreateButton("DockExpandNow", stateRow.transform, "展开规则卡片", 12f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                SetHudDockCollapsed(IsActiveHudContextInRun(), collapsed: false, persist: true);
                RefreshExperienceControlsUi();
            }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
        NativeUguiFactory.SetLayout(btnExpand.Root, minW: 108f, prefW: 116f, minH: 26f);
        _experienceControlRefreshers.Add(() => StyleSelectableChip(btnExpand, !IsEffectiveHudDockCollapsed(IsActiveHudContextInRun())));

        AddSimpleConfigToggle(
            dockCard.transform,
            "空闲 6 秒自动收起为贴边按钮（可选；关闭时展开的卡片保持常驻可见）",
            IsHudDockAutoTuckIdleEnabled,
            SetHudDockAutoTuckIdle);

        AddSimpleConfigToggle(
            dockCard.transform,
            "主菜单默认收起为贴边 F8 按钮（浏览英雄/藏品/图鉴时更清爽）",
            () => IsHudDockCollapsed(isInRun: false),
            val =>
            {
                SetHudDockCollapsed(isInRun: false, collapsed: val, persist: true);
                RefreshExperienceControlsUi();
            });

        AddSimpleConfigToggle(
            dockCard.transform,
            "局内默认收起为贴边 F8 按钮（推荐开启，清晰可见且不遮挡卡牌、商店与技能）",
            () => IsHudDockCollapsed(isInRun: true),
            val =>
            {
                SetHudDockCollapsed(isInRun: true, collapsed: val, persist: true);
                RefreshExperienceControlsUi();
            });

        // ── 局内「无感极速视觉重置」快捷刷新配置（防偶发叠图/残影/错位兜底） ──
        var qrTitle = _ui.CreateText("QrTitle", dockCard.transform,
            "画面无感极速重置（兜底一键刷新 · 不退主菜单 · 零丢失对局状态）",
            13.5f, NativeUguiFactory.ColGold, FontStyles.Bold);
        NativeUguiFactory.SetLayout(qrTitle.gameObject, minH: 22f);

        _ui.CreateText("QrDesc", dockCard.transform,
            "轻点侧边「刷新」或按快捷键立即清空脏对象池并原位重建纯净视图（约 0.2 秒无黑屏）；若遇极端原生卡死，可长按侧边按钮 1.1 秒触发无缝跳过大厅重进。",
            11.8f, NativeUguiFactory.ColCream);

        AddSimpleConfigToggle(
            dockCard.transform,
            "局内侧边常驻「刷新」快捷按钮（贴在 F8 按钮上方，轻点 L1 无感刷新 / 长按 L2 无缝重进）",
            BazaarLauncher.Modules.VisualQuickResetModule.IsSideButtonEnabled,
            val =>
            {
                BazaarLauncher.Modules.VisualQuickResetModule.SetSideButtonEnabled(val);
                RefreshHudOverlays(force: true);
                RefreshExperienceControlsUi();
            });

        var qrHkRow = _ui.CreateHorizontalRow("QrHotkeyRow", dockCard.transform, spacing: 6f);
        var qrHkLbl = _ui.CreateText("Lbl", qrHkRow.transform, "刷新快捷键：", 13f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(qrHkLbl.gameObject, minW: 112f, prefW: 118f, minH: 26f);

        (string Key, string Label)[] qrKeyOpts =
        {
            ("F5", "F5 (默认)"),
            ("F7", "F7"),
            ("F9", "F9"),
            ("None", "关闭热键"),
        };
        for (int i = 0; i < qrKeyOpts.Length; i++)
        {
            var opt = qrKeyOpts[i];
            var btn = _ui.CreateButton("QrHk_" + opt.Key, qrHkRow.transform, opt.Label, 12f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
                {
                    BazaarLauncher.Modules.VisualQuickResetModule.SetConfiguredHotkey(opt.Key);
                    MarkHudDirty();
                    RefreshHudOverlays(force: true);
                    RefreshExperienceControlsUi();
                    SetStatus(opt.Key == "None" ? "已关闭局内快捷刷新热键" : $"局内一键无感刷新快捷键已设为 {opt.Key}", false);
                }, NativeUguiFactory.ColGoldDim, padH: 8, padV: 2);
            NativeUguiFactory.SetLayout(btn.Root, minW: 78f, prefW: 88f, minH: 26f);
            _experienceControlRefreshers.Add(() => StyleSelectableChip(btn,
                string.Equals(BazaarLauncher.Modules.VisualQuickResetModule.GetConfiguredHotkey(), opt.Key, StringComparison.Ordinal)));
        }

        var qrActRow = _ui.CreateHorizontalRow("QrActionRow", dockCard.transform, spacing: 8f);
        var qrActLbl = _ui.CreateText("Lbl", qrActRow.transform, "立即执行：", 13f, NativeUguiFactory.ColCream, wrap: false);
        NativeUguiFactory.SetLayout(qrActLbl.gameObject, minW: 112f, prefW: 118f, minH: 28f);

        var btnQrL1 = _ui.CreateButton("BtnQrL1Now", qrActRow.transform, "立即无感刷新 (L1)", 12.2f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
            {
                if (_isOpen) ClosePanel();
                BazaarLauncher.Modules.VisualQuickResetModule.Instance?.TriggerL1QuickReset("f8_panel");
            }, NativeUguiFactory.ColGold, padH: 10, padV: 2);
        NativeUguiFactory.SetLayout(btnQrL1.Root, minW: 138f, prefW: 148f, minH: 28f);

        var btnQrL2 = _ui.CreateButton("BtnQrL2Now", qrActRow.transform, "深度无缝重进 (L2)", 12.2f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, new Color(1f, 0.80f, 0.42f, 1f), () =>
            {
                if (_isOpen) ClosePanel();
                BazaarLauncher.Modules.VisualQuickResetModule.Instance?.TriggerL2DeepReenter("f8_panel");
            }, NativeUguiFactory.ColGoldDim, padH: 10, padV: 2);
        NativeUguiFactory.SetLayout(btnQrL2.Root, minW: 138f, prefW: 148f, minH: 28f);
    }

    private void BuildLegacyPerformanceAndDiagnosticsCard(Transform parent)
    {
        var perfCard = _ui.CreateCard("PerfUnifiedCard", parent, NativeUguiFactory.ColCardBg, NativeUguiFactory.ColGoldDim, padH: 14, padV: 10, spacing: 8f);
        _ui.CreateText("Title", perfCard.transform, "卡片 4 · 原有底层性能遥测、10 项引擎优化与模块健康诊断", 15.5f, NativeUguiFactory.ColGold, FontStyles.Bold);

        // 实时遥测仪表盘
        var liveBox = _ui.CreateCard("PerfLiveSubBox", perfCard.transform, NativeUguiFactory.ColSubCardBg, NativeUguiFactory.ColGoldDim, padH: 12, padV: 8, spacing: 6f);
        _perfLiveHeaderText = _ui.CreateText("LiveHeader", liveBox.transform, "FPS -- | 1% Low -- | 帧时间 -- ms | 托管堆 -- MB | Ping -- ms", 14.5f, NativeUguiFactory.ColEmeraldText, FontStyles.Bold);
        _perfLiveDetailText = _ui.CreateText("LiveDetail", liveBox.transform, "正在采集...", 12.5f, NativeUguiFactory.ColCream);

        // 一键三档预设 + 动作按钮
        var presetRow = _ui.CreateHorizontalRow("PresetRow", liveBox.transform, spacing: 8f);
        CreatePerfProfileBtn(presetRow.transform, "原版默认", "Official");
        CreatePerfProfileBtn(presetRow.transform, "均衡流畅 (推荐)", "Balanced");
        CreatePerfProfileBtn(presetRow.transform, "极致低配省显存", "UltraLow");

        var btnPing = _ui.CreateButton("BtnPing", presetRow.transform, "测速 /api/ping", 12.5f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                PerfOptimizerModule.Instance?.TriggerPingProbeBackground();
                SetStatus("正在探测自建服 /api/ping 延迟...", false);
            });
        NativeUguiFactory.SetLayout(btnPing.Root, minW: 118f, prefW: 126f, minH: 30f);

        var btnClean = _ui.CreateButton("BtnClean", presetRow.transform, "温和回收内存", 12.5f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, () =>
            {
                PerfOptimizerModule.Instance?.TriggerManualGentleCleanup();
                SetStatus("已触发非战斗安全增量 GC 与未引用纹理回收", false);
            });
        NativeUguiFactory.SetLayout(btnClean.Root, minW: 110f, prefW: 118f, minH: 30f);

        var btnExport = _ui.CreateButton("BtnExportDiag", presetRow.transform, "一键打包诊断包", 12.5f,
            NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, ExportDiagnosticReportToDisk, NativeUguiFactory.ColGold);
        NativeUguiFactory.SetLayout(btnExport.Root, minW: 126f, prefW: 134f, minH: 30f);

        // 对齐安卓端：存在外置预设云服（hub-presets.json）或当前连接有效远程服时展示远端手动上报按钮
        if (PcDiagnosticsBundler.HasEffectiveRemoteReportTarget())
        {
            var btnUploadDiag = _ui.CreateButton("BtnUploadDiag", presetRow.transform, "手动上报诊断包", 12.5f,
                NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColCream, UploadDiagnosticReportToServer);
            NativeUguiFactory.SetLayout(btnUploadDiag.Root, minW: 122f, prefW: 130f, minH: 30f);
        }

        // 原有运行时 Harmony 性能优化独立开关
        _ui.CreateText("OptsTitle", perfCard.transform, "运行时 Harmony 性能优化开关（全部实时生效、可安全降级）", 14f, NativeUguiFactory.ColGold, FontStyles.Bold);
        var optList = _ui.CreateVerticalGroup("PerfOptsList", perfCard.transform, spacing: 5f);

        AddPerfToggle(optList.transform, "显示左上角实时性能角标 HUD（零射线开销）", () => PerfOptimizerModule.ShowPerfHudOverlay, v => PerfOptimizerModule.ShowPerfHudOverlay = v);
        AddPerfToggle(optList.transform, "[A-1] 修复原版 PerformanceController -1 帧率恒负降频 Bug", () => PerfOptimizerModule.OptFixNegativeFpsBug, v => PerfOptimizerModule.OptFixNegativeFpsBug = v);
        AddPerfToggle(optList.transform, "[A-2] 跳过高开销全屏弹窗高斯模糊（大幅降核显 GPU 占用）", () => PerfOptimizerModule.OptBlurDownsampleOrSkip, v => PerfOptimizerModule.OptBlurDownsampleOrSkip = v);
        AddPerfToggle(optList.transform, "[A-3] 修复 CameraQualityController 切场景事件双倍订阅泄漏", () => PerfOptimizerModule.OptFixCameraLeak, v => PerfOptimizerModule.OptFixCameraLeak = v);
        AddPerfToggle(optList.transform, "[A-4] 战斗高倍速读条 60/120+ FPS 丝滑线性插值优化", () => PerfOptimizerModule.OptCombatHighSpeedSmooth, v => PerfOptimizerModule.OptCombatHighSpeedSmooth = v);
        AddPerfToggle(optList.transform, "[A-5] 战斗高并发 VFX / 飘字安全限流（防止后期连发流掉帧）", () => PerfOptimizerModule.OptVfxThrottle, v => PerfOptimizerModule.OptVfxThrottle = v);
        AddPerfToggle(optList.transform, "[A-6] SoundManager 同音轨重复加载句柄防泄漏保护", () => PerfOptimizerModule.OptAudioHandleGuard, v => PerfOptimizerModule.OptAudioHandleGuard = v);
        AddPerfToggle(optList.transform, "[A-7] AssetLoader.DoesAddressExist O(1) 缓存与切场景冷资产清理", () => PerfOptimizerModule.OptAssetLoaderCacheAndLru, v => PerfOptimizerModule.OptAssetLoaderCacheAndLru = v);
        AddPerfToggle(optList.transform, "[A-8] MainMenuBaseView 主大厅导航节流（消除每帧 LINQ GC）", () => PerfOptimizerModule.OptMainMenuNavThrottle, v => PerfOptimizerModule.OptMainMenuNavThrottle = v);
        AddPerfToggle(optList.transform, "[A-9] CardTooltipController 同帧布局脏重建合并节流", () => PerfOptimizerModule.OptTooltipLayoutThrottle, v => PerfOptimizerModule.OptTooltipLayoutThrottle = v);
        AddPerfToggle(optList.transform, "[A-10] 战斗 1.5ms 增量 GC 护航 + 切大厅节流卸载 + 静音冗余日志", () => PerfOptimizerModule.OptSceneIncrementalGc, v =>
        {
            PerfOptimizerModule.OptSceneIncrementalGc = v;
            PerfOptimizerModule.OptMuteVerboseAppLogger = v;
        });
        AddPerfToggle(optList.transform, "[A-11] 拖拽悬停去重与 DOTween 补间状态守卫（降低棋盘拖拽掉帧）", () => PerfOptimizerModule.OptDragHoverGuard, v => PerfOptimizerModule.OptDragHoverGuard = v);

        // 模块运行状态与 Harmony 降级/熔断诊断列表
        _ui.CreateText("HealthTitle", perfCard.transform, "BazaarModKit 全部模块健康与熔断诊断表", 14f, NativeUguiFactory.ColGold, FontStyles.Bold);
        _perfModulesHealthContainer = _ui.CreateVerticalGroup("PerfHealthList", perfCard.transform, spacing: 4f).transform;
    }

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

    private void AddSimpleConfigToggle(Transform parent, string label, Func<bool> getter, Action<bool> setter)
    {
        var th = _ui.CreateToggle("CfgOpt_" + label.GetHashCode(), parent, label, getter(), val => setter(val), fontSize: 13.5f);
        _experienceControlRefreshers.Add(() => th.Toggle.SetIsOnWithoutNotify(getter()));
    }

    private void AddQoLToggle(Transform parent, string label, Func<BepInEx.Configuration.ConfigEntry<bool>> entryAccessor)
    {
        bool init = entryAccessor()?.Value ?? false;
        var th = _ui.CreateToggle("QoLOpt_" + label.GetHashCode(), parent, label, init, val =>
        {
            var entry = entryAccessor();
            if (entry != null)
            {
                entry.Value = val;
                try { entry.ConfigFile?.Save(); } catch { }
            }
            QoLConvenienceModule.Instance?.ApplyHotSettingsOnMainThread();
        }, fontSize: 13.5f);
        _experienceControlRefreshers.Add(() => th.Toggle.SetIsOnWithoutNotify(entryAccessor()?.Value ?? false));
    }

    private void AddAdvisorToggle(Transform parent, string label, Func<BepInEx.Configuration.ConfigEntry<bool>> entryAccessor)
    {
        bool init = entryAccessor()?.Value ?? false;
        var th = _ui.CreateToggle("AdvOpt_" + label.GetHashCode(), parent, label, init, val =>
        {
            var entry = entryAccessor();
            if (entry != null)
            {
                entry.Value = val;
                BazaarLauncherPlugin.NotifyAdvisorHudConfigChanged();
            }
        }, fontSize: 13.5f);
        _experienceControlRefreshers.Add(() => th.Toggle.SetIsOnWithoutNotify(entryAccessor()?.Value ?? false));
    }

    private void SetAllQoLToggles(bool enabled)
    {
        var entries = new[]
        {
            BazaarLauncherPlugin.AutoSkipPvePostCombat,
            BazaarLauncherPlugin.MuteIdleVoice,
            BazaarLauncherPlugin.SkipTinyWorldFlash,
            BazaarLauncherPlugin.SkipPvpVsIntro,
            BazaarLauncherPlugin.SkipBoardRevealEffect,
            BazaarLauncherPlugin.FastChestOpening,
            BazaarLauncherPlugin.QuickSurrenderButton,
            BazaarLauncherPlugin.HeroRandomExclude,
        };
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i] != null) entries[i].Value = enabled;
        }
        try { BazaarLauncherPlugin.AutoSkipPvePostCombat?.ConfigFile?.Save(); } catch { }
        QoLConvenienceModule.Instance?.ApplyHotSettingsOnMainThread();
        SetStatus(enabled ? "已开启全部 8 项视听减负开关（实时生效）" : "已关闭全部 8 项视听减负开关（恢复原版演出）", false);
        RefreshExperienceControlsUi();
    }

    private void RefreshExperienceControlsUi()
    {
        for (int i = 0; i < _experienceControlRefreshers.Count; i++)
        {
            try { _experienceControlRefreshers[i](); } catch { }
        }
        if (_qolExcludedHeroesSummaryText != null)
        {
            var excl = GetExcludedRandomHeroesSnapshot();
            if (excl == null || excl.Count == 0)
            {
                _qolExcludedHeroesSummaryText.text = "当前随机英雄排除名单：无（在主大厅右键任意英雄或点击角标即可加入排除）";
                _qolExcludedHeroesSummaryText.color = NativeUguiFactory.ColMuted;
            }
            else
            {
                var zhNames = new List<string>(excl.Count);
                for (int i = 0; i < excl.Count; i++) zhNames.Add(FormatHeroZh(excl[i]));
                _qolExcludedHeroesSummaryText.text = $"当前随机英雄排除名单（{excl.Count}）：{string.Join("、", zhNames)}";
                _qolExcludedHeroesSummaryText.color = NativeUguiFactory.ColGold;
            }
        }
    }

    private void CreatePerfProfileBtn(Transform parent, string label, string profileId)
    {
        var btn = _ui.CreateButton("Prof_" + profileId, parent, label, 12.5f,
            NativeUguiFactory.ColBtnNormal, NativeUguiFactory.ColBtnHover, NativeUguiFactory.ColGold, () =>
            {
                PerfOptimizerModule.Instance?.ApplyProfile(profileId, persist: true);
                SetStatus($"已切换性能预设：{label}", false);
                RefreshPerformanceTabFull();
            }, NativeUguiFactory.ColGoldDim);
        NativeUguiFactory.SetLayout(btn.Root, minW: 116f, prefW: 126f, minH: 30f);
    }

    private void AddPerfToggle(Transform parent, string label, Func<bool> getter, Action<bool> setter)
    {
        var th = _ui.CreateToggle("PerfOpt_" + label.GetHashCode(), parent, label, getter(), val =>
        {
            setter(val);
            PerfOptimizerModule.Instance?.ApplyQualityTweaksNow();
            PerfOptimizerModule.Instance?.SaveConfigToStore();
        });
        _perfToggleRefreshers.Add(() => th.Toggle.SetIsOnWithoutNotify(getter()));
    }

    private void RefreshPerformanceTabFull()
    {
        RefreshExperienceControlsUi();
        for (int i = 0; i < _perfToggleRefreshers.Count; i++)
        {
            try { _perfToggleRefreshers[i](); } catch { }
        }
        RefreshPerformanceTabLiveMetrics();

        if (_perfModulesHealthContainer == null) return;
        ClearChildren(_perfModulesHealthContainer);
        var snaps = BazaarLauncherPlugin.Host?.GetHealthSnapshots() ?? Array.Empty<ModHealthSnapshot>();
        foreach (var s in snaps)
        {
            var captured = s;
            var row = _ui.CreateHorizontalRow("Health_" + captured.ModId, _perfModulesHealthContainer, spacing: 6f);
            string stateZh = FormatLifecycleStateZh(captured.State);
            string errPart = string.IsNullOrEmpty(captured.LastError) ? string.Empty : $" | 最近错误: {Truncate(captured.LastError, 48)}";
            Color col = captured.State == ModLifecycleState.Quarantined ? NativeUguiFactory.ColErrorText
                : captured.State == ModLifecycleState.Degraded ? NativeUguiFactory.ColGold
                : NativeUguiFactory.ColCream;

            var txt = _ui.CreateText("Txt", row.transform,
                $"• {captured.Name} [{stateZh}] · 补丁 {captured.PatchSucceeded}/{captured.PatchAttempted} (降级 {captured.PatchDegraded}) · 故障 {captured.FaultCount}{errPart}",
                12.5f, col);
            NativeUguiFactory.SetLayout(txt.gameObject, flexW: 1f, minH: 24f);

            if (captured.State == ModLifecycleState.Quarantined)
            {
                var resetBtn = _ui.CreateButton("Reset", row.transform, "解除熔断", 12f,
                    NativeUguiFactory.ColGoldBtn, NativeUguiFactory.ColGoldBtnHover, Color.white, () =>
                    {
                        BazaarLauncherPlugin.Host?.TryResetQuarantinedModule(captured.ModId);
                        RefreshPerformanceTabFull();
                    }, padH: 6, padV: 2);
                NativeUguiFactory.SetLayout(resetBtn.Root, minW: 78f, prefW: 82f, minH: 24f);
            }
        }
    }

    private void RefreshPerformanceTabLiveMetrics()
    {
        var perf = PerfOptimizerModule.Instance;
        if (perf == null) return;
        var snap = perf.GetLatestSnapshot();

        if (_perfLiveHeaderText != null)
        {
            string pingStr = snap.PingMs >= 0 ? $"{snap.PingMs} ms (±{snap.PingJitterMs} ms)" : "离线/未探测";
            _perfLiveHeaderText.text =
                $"FPS {snap.Fps:0.0}  |  1% Low {snap.OnePercentLowFps:0.0}  |  帧时间 {snap.FrameTimeMs:0.00} ms  |  托管堆 {snap.ManagedHeapMb:0.0} MB  |  Ping {pingStr}";
        }

        if (_perfLiveDetailText != null)
        {
            _perfLiveDetailText.text =
                $"当前档位: {snap.ActiveProfile} | 场景: {snap.SceneName} | 活跃 VFX: {snap.ActiveVfxCount} (累计限流 {snap.ThrottledVfxCount}) | 自定义卡图缓存: {snap.CachedCustomTextures} 张 ({snap.CachedCustomTextureVramMb:0.00} MB) | 云端拦截外联: {CloudGuard.BlockedExternalCount} 次";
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
