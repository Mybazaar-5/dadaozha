using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Reflection;
using BazaarHub.Models;
using BazaarHub.Services;

namespace BazaarHub.UI;

/// <summary>
/// 主窗体侧边栏 / 顶栏及云存档弹窗在指定 DPI 下的权威像素度量（单一真源：运行时与 --self-test 共用，彻底杜绝 4K 200%/250% 裁切）。
/// </summary>
public readonly record struct HubChromeDpiMetrics(
    int SidebarWidth,
    int BrandPanelHeight,
    int NavButtonHeight,
    int SidebarSponsorBtnHeight,
    int SidebarQqBtnHeight,
    int TopPillHeight,
    int CloudInputHeight,
    int CloudLoginBtnHeight,
    int CloudUploadBtnHeight,
    int CloudRestoreRowHeight,
    int CloudPillHeight,
    int CloudActionBtnMinHeight);

/// <summary>
/// 大盗扎自建服启动器主窗体。
/// 采用「暗黑黑曜石 × 暖鎏金」现代桌面架构：DWM 暗黑原生标题栏、精致左侧矢量导航栏、
/// 顶部全局状态条（含醒目 Steam PTR 测试服提示胶囊、实时节点状态与目录状态）以及无闪烁 4 页平滑内容舞台。
/// </summary>
public sealed class MainForm : Form
{
    public static HubChromeDpiMetrics ComputeChromeDpiMetrics(float dpi) => new(
        SidebarWidth: HubDpiLayout.ScalePx(240, dpi),
        BrandPanelHeight: HubDpiLayout.ScalePx(86, dpi),
        NavButtonHeight: HubDpiLayout.ScalePx(46, dpi),
        SidebarSponsorBtnHeight: HubDpiLayout.ScalePx(38, dpi),
        SidebarQqBtnHeight: HubDpiLayout.ScalePx(36, dpi),
        TopPillHeight: HubDpiLayout.ScalePx(28, dpi),
        CloudInputHeight: HubDpiLayout.ScalePx(40, dpi),
        CloudLoginBtnHeight: HubDpiLayout.ScalePx(46, dpi),
        CloudUploadBtnHeight: HubDpiLayout.ScalePx(48, dpi),
        CloudRestoreRowHeight: HubDpiLayout.ScalePx(46, dpi),
        CloudPillHeight: HubDpiLayout.ScalePx(26, dpi),
        CloudActionBtnMinHeight: HubDpiLayout.ScalePx(36, dpi));

    /// <summary>Phase 2 双端 100% 同构层 A 四栏导航契约（同名、同位、同序）。</summary>
    public static readonly string[] UnifiedNavTitles =
    {
        "启动与换服",
        "Mod 与换肤",
        "工坊与编排",
        "存档与诊断"
    };

    private HubPresetConfig _preset = HubPresetRegistry.Current;
    private readonly GameLocatorService _locator = new();
    private readonly StandaloneClientService _standaloneClientService = new();
    private readonly LauncherConfigService _configService = new();
    private readonly ServerProbeService _probeService = new();
    private readonly UpdateSyncService _syncService = new();
    private readonly PerformanceTunerService _perfService = new();
    private readonly StandaloneServerHost _standaloneHost = new();
    private readonly DiagnosticsExportService _diagService = new();
    private readonly CommunityModClient _communityClient = new();
    private readonly OssOnlineUpdateService _ossUpdateService = new();
    private readonly HttpClient _saveBackupHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _saveTransferHttp = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly CloudSaveSyncService _cloudSaveService;
    private readonly ToolTip _toolTip = HubTheme.CreateDarkToolTip();

    private readonly TableLayoutPanel _mainSplit;
    private readonly Panel _brandPanel;
    private readonly NavSidebarButton _navLaunch;
    private readonly NavSidebarButton _navSync;
    private readonly NavSidebarButton _navWorkshop;
    private readonly NavSidebarButton _navDiag;

    private readonly Label _lblSidebarMode;
    private readonly Label _lblSidebarGame;
    private readonly GoldButton _btnSidebarSponsor;
    private readonly GoldButton _btnSidebarQqGroup;
    private readonly System.Windows.Forms.Timer _qqCopyResetTimer;

    private readonly StatusPill _topPtrPill;
    private readonly StatusPill _topServerPill;
    private readonly StatusPill _topGamePill;
    private readonly StatusPill _topVersionPill;

    private readonly Panel _contentHost;
    private readonly QuickLaunchPage _launchPage;
    private readonly UpdateSyncPage _syncPage;
    private readonly WorkshopAndPlannerPage _workshopPlannerPage;
    private readonly DiagnosticsPage _diagPage;
    private readonly PerformanceTunerPage _perfPage;

    private readonly Dictionary<ServerMode, ServerProbeResult> _probeResults = new();
    private readonly CancellationTokenSource _formCts = new();
    private readonly SemaphoreSlim _modePersistLock = new(1, 1);
    private HubPreferences _preferences = new();
    private GameInstallInfo? _gameInstall;
    private volatile bool _isClosing;
    private bool _isProbing;
    private bool _isLaunching;
    private bool _isSyncing;
    private bool _isTogglingStandalone;
    private bool _isApplyingPerf;
    private bool _isExportingDiagnostics;
    private bool _isTransferringMod;
    private bool _isBusySaveOperation;
    private bool _isCheckingOnlineUpdate;
    private bool _skipCloseConfirmForRestart;
    private bool _resourcesDisposed;
    private bool _communityModsLoadedOnce;
    private bool _perfOptionsEditedInHub;
    private bool _inPerfSubView;
    private int _currentPageIndex = -1;
    private Bitmap? _brandIconBitmap;
    private Icon? _appWindowIcon;

    private bool IsClosingOrDisposed => _isClosing || IsDisposed || Disposing;

    public MainForm()
    {
        SuspendLayout();
        _cloudSaveService = new CloudSaveSyncService(_saveTransferHttp);
        Text = $"大盗扎自建服启动器 · BazaarHub v{LauncherConstants.HubVersion}";
        (_brandIconBitmap, _appWindowIcon) = LoadEmbeddedBrandIcons();
        if (_appWindowIcon != null)
        {
            Icon = _appWindowIcon;
        }
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(960, 600);
        Size = new Size(1220, 760);
        BackColor = HubTheme.BgWindow;
        ForeColor = HubTheme.TextPrimary;
        Font = HubTheme.FontBody;
        DoubleBuffered = true;

        HandleCreated += (_, _) => HubTheme.ApplyDarkWindowChrome(this);

        _mainSplit = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = HubTheme.BgWindow,
            Margin = new Padding(0)
        };
        HubTheme.EnableDoubleBuffer(_mainSplit);
        _mainSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 240));
        _mainSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        // ── 1. 左侧黑曜石现代导航栏 ──────────────────────────────────────
        var sidebar = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = HubTheme.BgSidebar,
            Padding = new Padding(0, 0, 1, 0)
        };
        HubTheme.EnableDoubleBuffer(sidebar);
        sidebar.Paint += (_, e) =>
        {
            using var pen = new Pen(HubTheme.BorderHairline, 1f);
            e.Graphics.DrawLine(pen, sidebar.Width - 1, 0, sidebar.Width - 1, sidebar.Height);
        };

        _brandPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 86,
            BackColor = HubTheme.BgSidebar
        };
        _brandPanel.Paint += PaintBrandHeader;

        var navContainer = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = HubTheme.BgSidebar,
            Padding = new Padding(0, 12, 0, 10),
            Margin = new Padding(0)
        };
        navContainer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        navContainer.Controls.Add(CreateNavGroupLabel("功能导航"));

        _navLaunch = new NavSidebarButton { Text = UnifiedNavTitles[0], Icon = HubIconKind.Launch, Dock = DockStyle.Top, Height = 46, Margin = new Padding(0, 0, 0, 6) };
        _navSync = new NavSidebarButton { Text = UnifiedNavTitles[1], Icon = HubIconKind.Sync, Dock = DockStyle.Top, Height = 46, Margin = new Padding(0, 0, 0, 6) };
        _navWorkshop = new NavSidebarButton { Text = UnifiedNavTitles[2], Icon = HubIconKind.Workshop, BadgeText = "Web", Dock = DockStyle.Top, Height = 46, Margin = new Padding(0, 0, 0, 6) };
        _navDiag = new NavSidebarButton { Text = UnifiedNavTitles[3], Icon = HubIconKind.Diagnostics, Dock = DockStyle.Top, Height = 46, Margin = new Padding(0, 0, 0, 6) };

        _navLaunch.Click += (_, _) => SelectPage(0);
        _navSync.Click += (_, _) => SelectPage(1);
        _navWorkshop.Click += (_, _) => SelectPage(2);
        _navDiag.Click += (_, _) => SelectPage(3);

        navContainer.Controls.Add(_navLaunch);
        navContainer.Controls.Add(_navSync);
        navContainer.Controls.Add(_navWorkshop);
        navContainer.Controls.Add(_navDiag);

        // 侧边栏底部状态卡
        var footerWrap = new Panel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = HubTheme.BgSidebar,
            Padding = new Padding(12, 8, 12, 12)
        };
        var footerCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardBackColor = ColorTranslator.FromHtml("#10141D"),
            CardTopColor = ColorTranslator.FromHtml("#141925"),
            Padding = new Padding(12, 10, 12, 10)
        };

        var footerStack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        footerStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _lblSidebarMode = new Label
        {
            Text = $"模式：{FormatModeName(_preset.DefaultMode)}",
            Font = HubTheme.FontSmallBold,
            ForeColor = HubTheme.GoldLight,
            BackColor = Color.Transparent,
            Dock = DockStyle.Top,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        };
        _lblSidebarGame = new Label
        {
            Text = "游戏：等待检测...",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            BackColor = Color.Transparent,
            Dock = DockStyle.Top,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        var lblVersionFooter = new Label
        {
            Text = $"BazaarHub v{LauncherConstants.HubVersion}",
            Font = HubTheme.FontCaption,
            ForeColor = HubTheme.TextMuted,
            BackColor = Color.Transparent,
            Dock = DockStyle.Top,
            AutoSize = true,
            Margin = new Padding(0)
        };
        footerStack.Controls.Add(_lblSidebarMode, 0, 0);
        footerStack.Controls.Add(_lblSidebarGame, 0, 1);
        footerStack.Controls.Add(lblVersionFooter, 0, 2);
        footerCard.Controls.Add(footerStack);
        footerWrap.Controls.Add(footerCard);

        // 侧边栏社区与自愿赞助快捷入口（固定位于底部状态卡正上方，全页面常驻可见）
        _qqCopyResetTimer = new System.Windows.Forms.Timer { Interval = 2500 };

        var communityWrap = new Panel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = HubTheme.BgSidebar,
            Padding = new Padding(12, 4, 12, 4)
        };

        _btnSidebarSponsor = new GoldButton
        {
            Text = "☕ 请作者喝杯咖啡",
            Variant = GoldButtonVariant.PrimaryGold,
            Dock = DockStyle.Top,
            Height = 36,
            CornerRadius = 8,
            Margin = new Padding(0)
        };
        _btnSidebarSponsor.Click += (_, _) => ShowSponsorDialog();
        _toolTip.SetToolTip(
            _btnSidebarSponsor,
            "本项目永久开源免费，赞助完全自愿、无任何付费门槛。\n点击查看支付宝 / 微信赞赏码与捐赠致谢墙。");

        var communitySpacer = new Panel
        {
            Dock = DockStyle.Top,
            Height = 6,
            BackColor = Color.Transparent
        };

        _btnSidebarQqGroup = new GoldButton
        {
            Text = $"💬 QQ群 {SponsorDialog.QqGroupNumber}",
            Variant = GoldButtonVariant.OutlineGold,
            Dock = DockStyle.Top,
            Height = 34,
            CornerRadius = 8,
            Margin = new Padding(0)
        };
        _btnSidebarQqGroup.Click += (_, _) => CopyQqGroupToClipboard(showDialogFeedback: true);
        _qqCopyResetTimer.Tick += (_, _) =>
        {
            _qqCopyResetTimer.Stop();
            if (!IsClosingOrDisposed && !_btnSidebarQqGroup.IsDisposed)
            {
                _btnSidebarQqGroup.Variant = GoldButtonVariant.OutlineGold;
                _btnSidebarQqGroup.Text = $"💬 QQ群 {SponsorDialog.QqGroupNumber}";
            }
        };
        _toolTip.SetToolTip(
            _btnSidebarQqGroup,
            $"点击一键复制 QQ 群号 {SponsorDialog.QqGroupNumber} 并唤起【大盗扎交流群】加群页面");

        // DockStyle.Top 按添加逆序自上而下排布：先添加下方的 QQ 群按钮与间隔，再添加上方的赞助按钮
        communityWrap.Controls.Add(_btnSidebarQqGroup);
        communityWrap.Controls.Add(communitySpacer);
        communityWrap.Controls.Add(_btnSidebarSponsor);

        // DockStyle.Bottom 按添加顺序从下往上堆叠：footerWrap 贴底，communityWrap 紧贴其上
        sidebar.Controls.Add(footerWrap);
        sidebar.Controls.Add(communityWrap);
        sidebar.Controls.Add(navContainer);
        sidebar.Controls.Add(_brandPanel);

        // ── 2. 右侧主区域（顶部全局状态条 + 无闪烁内容舞台）───────────────
        var rightArea = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = HubTheme.BgWindow,
            Margin = new Padding(0)
        };
        HubTheme.EnableDoubleBuffer(rightArea);
        rightArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        rightArea.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightArea.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // 顶部全局状态条（弹性高度，支持 100%~250% 高 DPI 零裁切）
        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = HubTheme.Surface0,
            Padding = new Padding(18, 10, 18, 10),
            Margin = new Padding(0)
        };
        HubTheme.EnableDoubleBuffer(topBar);
        topBar.Paint += (_, e) =>
        {
            using var pen = new Pen(HubTheme.BorderHairline, 1f);
            e.Graphics.DrawLine(pen, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
        };

        var topBarGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        topBarGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        topBarGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        // 左侧醒目 PTR 测试服分支提示胶囊（红线必保）
        var topLeftFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Padding = new Padding(0),
            Margin = new Padding(0)
        };

        _topPtrPill = new StatusPill
        {
            Height = 27,
            Interactive = true,
            Margin = new Padding(0, 1, 8, 1)
        };
        _topPtrPill.SetState(
            PillTone.Blue,
            "独立客户端分轨 · 防 Steam 自动更新说明",
            showDot: false,
            icon: HubIconKind.Shield);
        _topPtrPill.Click += (_, _) => ShowPtrNoticeDialog();
        _toolTip.SetToolTip(
            _topPtrPill,
            "已全面适配官方正式版 21.x 并支持独立客户端分轨运行。\n点击查看如何一键创建独立客户端、隔离 Steam 自动更新及后续增量同步官方新内容。");
        topLeftFlow.Controls.Add(_topPtrPill);

        // 右侧全局状态胶囊组（节点连通灯 + 游戏路径状态 + 版本号）
        var topRightFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Padding = new Padding(8, 0, 0, 0),
            Margin = new Padding(0)
        };

        _topServerPill = new StatusPill { Height = 27, Interactive = true, Margin = new Padding(0, 1, 8, 1) };
        _topServerPill.SetState(PillTone.Neutral, "节点探测中", showDot: true);
        _topServerPill.Click += async (_, _) => await RefreshAllServerProbesAsync();
        _toolTip.SetToolTip(_topServerPill, "点击立即重新探测所有服务器节点延迟与在线状态");

        _topGamePill = new StatusPill { Height = 27, Interactive = true, Margin = new Padding(0, 1, 8, 1) };
        _topGamePill.SetState(PillTone.Neutral, "检测目录中", showDot: true);
        _topGamePill.Click += (_, _) => SelectPage(0);

        _topVersionPill = new StatusPill { Height = 27, Margin = new Padding(0, 1, 0, 1) };
        _topVersionPill.SetState(PillTone.Gold, $"v{LauncherConstants.HubVersion}", showDot: false);

        topRightFlow.Controls.Add(_topServerPill);
        topRightFlow.Controls.Add(_topGamePill);
        topRightFlow.Controls.Add(_topVersionPill);

        topBarGrid.Controls.Add(topLeftFlow, 0, 0);
        topBarGrid.Controls.Add(topRightFlow, 1, 0);
        topBar.Controls.Add(topBarGrid);

        // 内容舞台（预挂载全部 4 页，通过 Visible 切换实现零闪烁）
        _contentHost = new Panel { Dock = DockStyle.Fill, BackColor = HubTheme.BgWindow, Margin = new Padding(0) };
        HubTheme.EnableDoubleBuffer(_contentHost);

        _launchPage = new QuickLaunchPage { Dock = DockStyle.Fill, Visible = false };
        _syncPage = new UpdateSyncPage { Dock = DockStyle.Fill, Visible = false };
        _workshopPlannerPage = new WorkshopAndPlannerPage { Dock = DockStyle.Fill, Visible = false };
        _diagPage = new DiagnosticsPage { Dock = DockStyle.Fill, Visible = false };
        _perfPage = new PerformanceTunerPage { Dock = DockStyle.Fill, Visible = false };

        _contentHost.Controls.AddRange(new Control[] { _launchPage, _syncPage, _workshopPlannerPage, _diagPage, _perfPage });

        rightArea.Controls.Add(topBar, 0, 0);
        rightArea.Controls.Add(_contentHost, 0, 1);

        WireEvents();

        _mainSplit.Controls.Add(sidebar, 0, 0);
        _mainSplit.Controls.Add(rightArea, 1, 0);
        Controls.Add(_mainSplit);

        AutoScaleDimensions = HubDpiLayout.BaseDpiDimensions;
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(false);
        PerformLayout();

        HubDpiLayout.ApplyClampedBounds(
            this,
            logicalPreferredSize: new Size(1220, 760),
            logicalMinSize: new Size(960, 600),
            isClientSize: false);

        HandleCreated += (_, _) => ApplyMainChromeDpiMetrics();
        Shown += (_, _) => ApplyMainChromeDpiMetrics();
        DpiChanged += (_, _) =>
        {
            if (!IsClosingOrDisposed && IsHandleCreated)
            {
                try { BeginInvoke((Action)ApplyMainChromeDpiMetrics); } catch { }
            }
        };
        ApplyMainChromeDpiMetrics();

        SelectPage(0);

        Shown += async (_, _) => await InitializeOnStartupAsync();
        FormClosing += OnMainFormClosing;
    }

    private void ApplyMainChromeDpiMetrics()
    {
        if (IsClosingOrDisposed) return;

        float dpi = DeviceDpi > 0 ? DeviceDpi : HubDpiLayout.BaseDpi;
        HubChromeDpiMetrics m = ComputeChromeDpiMetrics(dpi);

        SuspendLayout();
        try
        {
            // 根治 TableLayoutPanel Absolute 列宽在 4K 200%/250% 下不随 DPI 缩放导致左侧栏被挤扁
            if (_mainSplit.ColumnStyles.Count > 0)
            {
                _mainSplit.ColumnStyles[0].SizeType = SizeType.Absolute;
                _mainSplit.ColumnStyles[0].Width = m.SidebarWidth;
            }
            _brandPanel.Height = m.BrandPanelHeight;

            foreach (NavSidebarButton nav in new[] { _navLaunch, _navSync, _navWorkshop, _navDiag })
            {
                nav.Height = m.NavButtonHeight;
            }

            int sponsorH = Math.Max(m.SidebarSponsorBtnHeight, _btnSidebarSponsor.GetPreferredSize(Size.Empty).Height);
            _btnSidebarSponsor.MinimumSize = new Size(0, sponsorH);
            _btnSidebarSponsor.Height = sponsorH;

            int qqH = Math.Max(m.SidebarQqBtnHeight, _btnSidebarQqGroup.GetPreferredSize(Size.Empty).Height);
            _btnSidebarQqGroup.MinimumSize = new Size(0, qqH);
            _btnSidebarQqGroup.Height = qqH;

            foreach (StatusPill pill in new[] { _topPtrPill, _topServerPill, _topGamePill, _topVersionPill })
            {
                Size pref = pill.GetPreferredSize(Size.Empty);
                int pillH = Math.Max(m.TopPillHeight, pref.Height);
                pill.Size = new Size(Math.Max(pill.Width, pref.Width), pillH);
            }
        }
        finally
        {
            ResumeLayout(true);
        }
    }

    /// <summary>
    /// 切换到指定功能页（0=启动与换服, 1=Mod 与换肤, 2=工坊与编排, 3=存档与诊断）。
    /// </summary>
    public void SelectPage(int index)
    {
        int clamped = Math.Clamp(index, 0, 3);
        if (_currentPageIndex == clamped && !_inPerfSubView) return;
        _currentPageIndex = clamped;
        _inPerfSubView = false;

        _navLaunch.Selected = clamped == 0;
        _navSync.Selected = clamped == 1;
        _navWorkshop.Selected = clamped == 2;
        _navDiag.Selected = clamped == 3;

        _contentHost.SuspendLayout();
        _launchPage.Visible = clamped == 0;
        _syncPage.Visible = clamped == 1;
        _workshopPlannerPage.Visible = clamped == 2;
        _diagPage.Visible = clamped == 3;
        _perfPage.Visible = false;

        Control active = clamped switch
        {
            1 => _syncPage,
            2 => _workshopPlannerPage,
            3 => _diagPage,
            _ => _launchPage
        };
        active.BringToFront();
        _contentHost.ResumeLayout(true);

        if (clamped == 1 && !_communityModsLoadedOnce && IsHandleCreated && Visible)
        {
            _communityModsLoadedOnce = true;
            _ = RefreshHubCommunityModsAsync();
        }
    }

    private void ShowPerformanceTunerSubView()
    {
        _currentPageIndex = 3;
        _inPerfSubView = true;
        _navLaunch.Selected = false;
        _navSync.Selected = false;
        _navWorkshop.Selected = false;
        _navDiag.Selected = true;

        _contentHost.SuspendLayout();
        _launchPage.Visible = false;
        _syncPage.Visible = false;
        _workshopPlannerPage.Visible = false;
        _diagPage.Visible = false;
        _perfPage.Visible = true;
        _perfPage.BringToFront();
        _contentHost.ResumeLayout(true);
    }

    private void WireEvents()
    {
        _standaloneHost.LifecycleMessage += msg =>
        {
            if (IsClosingOrDisposed) return;
            AppendLog($"[托管] {msg}");
            if (IsHandleCreated && !IsClosingOrDisposed)
            {
                try
                {
                    BeginInvoke(RefreshStandaloneStatusUi);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }
        };

        // 页面 1：快速启动与选服
        _launchPage.AutoLocateRequested += () => LocateGame(forceFullScan: true);
        _launchPage.BrowseGameDirRequested += BrowseGameDirectory;
        _launchPage.OpenGameDirRequested += () => OpenDirectorySafely(_gameInstall?.GameDirectory);
        _launchPage.DecoupleOrSyncStandaloneRequested += async () => await DecoupleOrSyncStandaloneClientAsync();
        _launchPage.ImportStandaloneZipRequested += async () => await ImportStandaloneBasePackZipAsync();
        _launchPage.SwitchToOfficialDirectoryRequested += SwitchToOfficialSteamDirectory;
        _launchPage.ServerModeChanged += mode =>
        {
            _preferences.SelectedMode = mode;
            _preferences.RememberedSelfHostedBypassSteam = _launchPage.RememberedSelfHostedBypassSteam;
            UpdateGlobalStatusSummary();
            SavePreferencesQuietly();
            _ = PersistModeSwitchInBackgroundAsync(mode);
        };
        _launchPage.ProbeRefreshRequested += async () => await RefreshAllServerProbesAsync();
        _launchPage.SavePlayerAndConfigRequested += () => SaveClientConfigFromUi(showFeedback: true);
        _launchPage.LaunchRequested += async () => await LaunchWorkflowAsync();
        _launchPage.OpenWorkshopRequested += async () => await OpenWorkshopInBrowserAsync();
        _launchPage.ToggleLocalServerRequested += async () => await ToggleStandaloneServerAsync();
        _launchPage.ExportSaveBackupRequested += async () => await ExportSaveBackupAsync();
        _launchPage.ImportSaveBackupRequested += async () => await ImportSaveBackupAsync();
        _launchPage.CloudSaveRequested += OpenCloudSaveDialog;
        _launchPage.AutoSyncCloudSaveToggled += HandleAutoSyncCloudSaveToggled;
        _launchPage.SaveTransferRequested += OpenSaveTransferDialog;
        _launchPage.CheckOnlineUpdateRequested += async () => await CheckAndApplyOnlineUpdateAsync();
        _launchPage.OpenSaveDirRequested += OpenSaveStateDirectory;
        _launchPage.CleanResidualsRequested += RunCleanUpdateResiduals;
        _launchPage.ShowUpdateGuideRequested += ShowPcUpdateAndSaveGuideDialog;

        // 页面 2：Mod 与换肤
        _syncPage.SyncRequested += async applyDownloads => await RunManualSyncAsync(applyDownloads);
        _syncPage.OpenWorkshopRequested += async () => await OpenWorkshopInBrowserAsync();
        _syncPage.CleanResidualsRequested += RunCleanUpdateResiduals;
        _syncPage.ShowUpdateGuideRequested += ShowPcUpdateAndSaveGuideDialog;
        _syncPage.RefreshCommunityModsRequested += async () => await RefreshHubCommunityModsAsync();
        _syncPage.DownloadCommunityModRequested += async modId => await DownloadHubCommunityModAsync(modId);
        _syncPage.DeleteCommunityModRequested += async modId => await DeleteHubCommunityModAsync(modId);
        _syncPage.UploadLocalModRequested += async () => await UploadHubLocalModAsync();
        _syncPage.FoilSkinsToggleRequested += async (unlockAll, autoEquipAll) => await UpdateHubFoilSkinsAsync(unlockAll, autoEquipAll);
        _syncPage.OpenModCacheRequested += () =>
        {
            if (_gameInstall?.IsValidGameInstall == true)
            {
                string cacheDir = Path.Combine(_gameInstall.GameDirectory, LauncherConstants.ModCacheRelativeDir);
                Directory.CreateDirectory(cacheDir);
                OpenDirectorySafely(cacheDir);
            }
            else
            {
                MessageBox.Show(this, "请先在「启动与换服」定位有效的游戏目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };

        // 页面 3：工坊与编排（外跳系统浏览器 /workshop 与 /planner）
        _workshopPlannerPage.OpenWorkshopRequested += async () => await OpenWorkshopInBrowserAsync();
        _workshopPlannerPage.OpenPlannerRequested += async () => await OpenPlannerInBrowserAsync();

        // 本体性能调优（整合于「存档与诊断」二级入口，保留全部能力）
        _perfPage.UserModifiedOptions += () => _perfOptionsEditedInHub = true;
        _perfPage.ApplyTuningRequested += async options => await ApplyPerformanceTuningAsync(options);
        _perfPage.RestorePureOfficialRequested += async () => await RestorePureOfficialAsync();

        // 页面 4：存档与诊断
        _diagPage.ExportSaveBackupRequested += async () => await ExportSaveBackupAsync();
        _diagPage.ImportSaveBackupRequested += async () => await ImportSaveBackupAsync();
        _diagPage.OpenSaveDirRequested += OpenSaveStateDirectory;
        _diagPage.CleanResidualsRequested += RunCleanUpdateResiduals;
        _diagPage.ShowUpdateGuideRequested += ShowPcUpdateAndSaveGuideDialog;
        _diagPage.OpenPerformanceTunerRequested += ShowPerformanceTunerSubView;
        _diagPage.OpenGameDirRequested += () => OpenDirectorySafely(_gameInstall?.GameDirectory);
        _diagPage.OpenBepInExLogDirRequested += () =>
        {
            if (_gameInstall?.IsValidGameInstall == true)
            {
                OpenDirectorySafely(Path.Combine(_gameInstall.GameDirectory, "BepInEx"));
            }
        };
        _diagPage.OpenUnityLogDirRequested += () =>
        {
            string? dir = DiagnosticsExportService.LocateUnityPlayerLogDirectory();
            if (dir != null)
            {
                OpenDirectorySafely(dir);
            }
            else
            {
                AppendLog("[警告] 未在 AppData\\LocalLow 检测到 Unity Player.log 目录（开启 -nolog 或尚未运行过游戏时无此目录）。");
                MessageBox.Show(this, "未找到 Unity Player.log 目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };
        _diagPage.NetworkTestRequested += async () => await RefreshAllServerProbesAsync();
        _diagPage.ExportDiagnosticsRequested += async () => await ExportDiagnosticsZipAsync();
        _diagPage.CopyCompactBundleRequested += async () => await CopyCompactDiagnosticsBundleAsync();
        _diagPage.UploadDiagnosticsRequested += async () => await UploadCompactDiagnosticsBundleAsync();
        _diagPage.SetRemoteUploadAvailable(ResolveHubRemoteReportEndpoint() != null);
    }

    private void ShowPtrNoticeDialog()
    {
        string recommendedSafeDir = StandaloneClientService.ResolveSafeStandaloneDirectory();
        string trackStatus = _gameInstall?.IsValidGameInstall == true && _gameInstall.HasNonAsciiPath
            ? $"当前状态：游戏目录（{_gameInstall.GameDirectory}）包含中文或特殊字符，建议一键迁到纯英文目录（{recommendedSafeDir}）或切回 Steam 官方目录。"
            : (_gameInstall?.IsIsolatedStandalone == true
                ? $"当前状态：已使用独立客户端（{_gameInstall.GameDirectory}），完全不受 Steam 自动更新影响。"
                : (_gameInstall?.IsSteamManagedDirectory == true
                    ? $"当前状态：正在直接使用 Steam 目录（{_gameInstall.GameDirectory}），建议点击「一键创建独立客户端」隔离 Steam 自动更新。"
                    : "当前状态：尚未创建独立客户端，可通过 Steam 一键创建或导入 PC 独立包完成部署。"));

        MessageBox.Show(
            this,
            "独立客户端说明（适配官方正式版 21.x）：\n\n" +
            trackStatus + "\n\n" +
            "为什么要使用独立客户端？\n" +
            "1. 官方 Steam 客户端随时可能自动更新，直接覆盖原目录易引发版本不匹配或进不去游戏；\n" +
            $"2. 点击「一键创建独立客户端」会把官方文件复制到纯英文安全目录（当前推荐：{recommendedSafeDir}），并自动隔离 Steam 更新；\n" +
            "3. 没有安装 Steam 的玩家可直接点击「导入独立包 (.zip)」导入 PC 独立包，解压即玩；\n" +
            "4. 若后续想改回使用 Steam 官方目录，随时可点击「切回 Steam 官方目录」。",
            "独立客户端说明",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private async Task DecoupleOrSyncStandaloneClientAsync()
    {
        if (_isLaunching)
        {
            MessageBox.Show(this, "当前正在执行启动或同步任务，请稍候再试。", "操作进行中", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // 若当前独立客户端位于含中文或特殊字符的路径，点击按钮直接执行一键迁移到纯英文目录
        if (_gameInstall?.IsValidGameInstall == true && _gameInstall.IsIsolatedStandalone && _gameInstall.HasNonAsciiPath)
        {
            await MigrateCurrentClientToSafeAsciiAsync();
            return;
        }

        // 1. 寻找官方源目录（优先本机 Steam 安装目录，否则弹窗让玩家选源目录）
        string? sourceOfficialDir = null;
        if (_gameInstall?.IsValidGameInstall == true && _gameInstall.IsSteamManagedDirectory)
        {
            sourceOfficialDir = _gameInstall.GameDirectory;
        }
        else
        {
            GameInstallInfo? official = _locator.LocateOfficialInstall(_gameInstall?.StandaloneManifest?.SyncedFromDirectory);
            sourceOfficialDir = official?.GameDirectory;
        }

        if (string.IsNullOrWhiteSpace(sourceOfficialDir))
        {
            using var srcDlg = new FolderBrowserDialog
            {
                Description = "请选择本机官方《The Bazaar》客户端目录（作为独立客户端的同步来源）",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false
            };
            if (srcDlg.ShowDialog(this) != DialogResult.OK) return;
            sourceOfficialDir = srcDlg.SelectedPath;
        }

        // 2. 确定纯英文目标独立目录（若当前已是纯英文独立客户端则原地增量同步，否则始终走安全纯英文目录）
        string targetDir = _gameInstall?.IsIsolatedStandalone == true
            && !string.IsNullOrWhiteSpace(_gameInstall.GameDirectory)
            && !_gameInstall.HasNonAsciiPath
            ? _gameInstall.GameDirectory
            : StandaloneClientService.ResolveSafeStandaloneDirectory();

        bool isIncrementalUpdate = StandaloneClientService.TryReadManifest(targetDir, out _);
        string confirmMsg = isIncrementalUpdate
            ? $"即将从官方客户端增量同步最新变更到独立目录：\n\n源目录：{sourceOfficialDir}\n目标目录：{targetDir}\n\n未变动文件将自动跳过，且完整保留您的本地配置与存档。是否继续？"
            : $"即将从官方客户端创建一份彻底隔离 Steam 自动更新的独立客户端：\n\n源目录：{sourceOfficialDir}\n独立目录：{targetDir}\n\n不会修改 Steam 原目录，约需 6 GB 磁盘空间。是否开始？";

        if (MessageBox.Show(this, confirmMsg, isIncrementalUpdate ? "同步官方客户端更新" : "一键创建独立客户端",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }

        _isLaunching = true;
        try
        {
            AppendLog($"[信息] 开始{(isIncrementalUpdate ? "增量同步" : "创建")}独立客户端：{sourceOfficialDir} -> {targetDir}");
            var progress = new Progress<(int Percent, string Status)>(p =>
            {
                if (!IsClosingOrDisposed)
                {
                    _launchPage.SetLaunchBusy(true, p.Status, p.Percent);
                }
            });

            var result = await _standaloneClientService.CloneOrSyncFromOfficialAsync(
                sourceOfficialDir, targetDir, progress, _formCts.Token);

            if (!result.Success)
            {
                AppendLog($"[错误] 独立客户端分轨失败：{result.Message}");
                MessageBox.Show(this, result.Message, "独立客户端操作失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            AppendLog($"[成功] {result.Message}");
            _launchPage.SetLaunchBusy(true, "正在为独立客户端部署启动插件并开启免 Steam 启动...", 98);
            GameInstallInfo isolatedInfo = _locator.InspectGameDirectory(result.TargetDirectory, "独立分轨客户端");
            isolatedInfo = EnsureStandaloneClientReady(
                isolatedInfo,
                preferredMode: _launchPage.SelectedMode,
                preferredPlayerName: _launchPage.PlayerNameInput,
                preferredCustomUrl: _launchPage.CustomServerUrl,
                preferredUnlockAll: _launchPage.UnlockEverything,
                preferredAcceptServerMods: _launchPage.AcceptServerMods);
            SetGameInstall(isolatedInfo);
            string readyTip = isolatedInfo.IsBepInExReady
                ? "已自动部署插件并开启免 Steam 启动，现在可直接点击「启动游戏」，不再受 Steam 自动更新影响。"
                : "独立目录已创建，点击「启动游戏」时将自动补齐插件并开启免 Steam 启动。";
            MessageBox.Show(
                this,
                $"{result.Message}\n\n独立目录：{result.TargetDirectory}\n{readyTip}",
                "独立客户端已就绪",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (OperationCanceledException)
        {
            AppendLog("[信息] 已取消独立客户端同步操作。");
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 独立客户端操作异常：{ex.Message}");
            MessageBox.Show(this, $"创建/同步独立客户端时发生错误：\n{ex.Message}", "操作失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _isLaunching = false;
            if (!IsClosingOrDisposed)
                _launchPage.SetLaunchBusy(false, "准备就绪", 0);
            RefreshGameInstallSnapshotQuietly();
        }
    }

    private async Task ImportStandaloneBasePackZipAsync()
    {
        if (_isLaunching)
        {
            MessageBox.Show(this, "当前正在执行启动或同步任务，请稍候再试。", "操作进行中", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var dlg = new OpenFileDialog
        {
            Title = "选择大盗扎 PC 独立基础资源包 (.zip)",
            Filter = "PC 独立基础资源包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string targetDir = _gameInstall?.IsIsolatedStandalone == true
            && !string.IsNullOrWhiteSpace(_gameInstall.GameDirectory)
            && !_gameInstall.HasNonAsciiPath
            ? _gameInstall.GameDirectory
            : StandaloneClientService.ResolveSafeStandaloneDirectory();

        _isLaunching = true;
        try
        {
            AppendLog($"[信息] 开始导入 PC 独立基础资源包：{dlg.FileName} -> {targetDir}");
            var progress = new Progress<(int Percent, string Status)>(p =>
            {
                if (!IsClosingOrDisposed)
                {
                    _launchPage.SetLaunchBusy(true, p.Status, p.Percent);
                }
            });

            var result = await _standaloneClientService.ImportFromBasePackZipAsync(
                dlg.FileName, targetDir, progress, _formCts.Token);

            if (!result.Success)
            {
                AppendLog($"[错误] 导入独立资源包失败：{result.Message}");
                MessageBox.Show(this, result.Message, "导入失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            AppendLog($"[成功] {result.Message}");
            _launchPage.SetLaunchBusy(true, "正在为独立客户端部署启动插件并开启免 Steam 启动...", 98);
            GameInstallInfo isolatedInfo = _locator.InspectGameDirectory(result.TargetDirectory, "独立分轨客户端");
            isolatedInfo = EnsureStandaloneClientReady(
                isolatedInfo,
                preferredMode: _launchPage.SelectedMode,
                preferredPlayerName: _launchPage.PlayerNameInput,
                preferredCustomUrl: _launchPage.CustomServerUrl,
                preferredUnlockAll: _launchPage.UnlockEverything,
                preferredAcceptServerMods: _launchPage.AcceptServerMods);
            SetGameInstall(isolatedInfo);
            string readyTip = isolatedInfo.IsBepInExReady
                ? "已自动部署插件并开启免 Steam 启动，现在可直接点击「启动游戏」开始游玩！"
                : "现在即可点击「启动游戏」，启动时会自动补齐插件并开启免 Steam 启动。";
            MessageBox.Show(
                this,
                $"{result.Message}\n\n独立目录：{result.TargetDirectory}\n{readyTip}",
                "导入完成",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (OperationCanceledException)
        {
            AppendLog("[信息] 已取消导入独立基础资源包。");
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 导入独立基础资源包异常：{ex.Message}");
            MessageBox.Show(this, $"导入过程中发生错误：\n{ex.Message}", "导入失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _isLaunching = false;
            if (!IsClosingOrDisposed)
                _launchPage.SetLaunchBusy(false, "准备就绪", 0);
            RefreshGameInstallSnapshotQuietly();
        }
    }

    private void SwitchToOfficialSteamDirectory()
    {
        if (_isLaunching)
        {
            MessageBox.Show(this, "当前正在执行启动或同步任务，请稍候再试。", "操作进行中", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        GameInstallInfo? official = _locator.LocateOfficialInstall(_gameInstall?.StandaloneManifest?.SyncedFromDirectory);
        if (official != null && official.IsValidGameInstall)
        {
            SetGameInstall(official);
            AppendLog($"[目录切换] 已切回官方目录：{official.GameDirectory}");
            _launchPage.SetLaunchBusy(false, $"已切回 Steam 官方目录：{official.GameDirectory}", 100);

            string msg = official.HasNonAsciiPath
                ? $"已切回官方目录：\n{official.GameDirectory}\n\n但该目录路径仍包含中文或特殊字符，可能导致无法正常进游戏。建议点击「创建英文独立端」部署到纯英文路径。"
                : $"已切回 Steam 官方目录：\n{official.GameDirectory}\n\n重启启动器或点击「自动探测」都会继续保持使用该目录。";
            MessageBox.Show(
                this,
                msg,
                "已切回官方目录",
                MessageBoxButtons.OK,
                official.HasNonAsciiPath ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            return;
        }

        DialogResult pick = MessageBox.Show(
            this,
            "本机未自动检测到 Steam 官方游戏目录。\n\n是否手动选择您的官方《The Bazaar》安装目录？",
            "未检测到官方目录",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (pick == DialogResult.Yes)
        {
            BrowseGameDirectory();
        }
    }

    private async Task<bool> MigrateCurrentClientToSafeAsciiAsync(string? targetSafeDirOverride = null)
    {
        if (_isLaunching)
        {
            MessageBox.Show(this, "当前正在执行启动或同步任务，请稍候再试。", "操作进行中", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        if (_gameInstall == null || !_gameInstall.IsValidGameInstall)
        {
            MessageBox.Show(this, "未找到有效的当前游戏目录，无法迁移。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        string oldDir = _gameInstall.GameDirectory;
        string safeDir = !string.IsNullOrWhiteSpace(targetSafeDirOverride)
            ? targetSafeDirOverride
            : StandaloneClientService.ResolveSafeStandaloneDirectory();

        DialogResult confirm = MessageBox.Show(
            this,
            "即将把当前游戏客户端迁移到纯英文目录，彻底解决路径含中文导致无法进游戏的问题：\n\n" +
            $"原目录：{oldDir}\n" +
            $"新目录：{safeDir}\n\n" +
            "迁移会自动保留您的玩家昵称、游戏设置与本地 Mod，不会删除原目录里的旧文件（需约 6 GB 可用空间）。是否立即开始？",
            "一键迁移到纯英文目录",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes)
        {
            return false;
        }

        _isLaunching = true;
        try
        {
            AppendLog($"[迁移] 开始将客户端从含中文路径迁移到纯英文目录：{oldDir} -> {safeDir}");
            var progress = new Progress<(int Percent, string Status)>(p =>
            {
                if (!IsClosingOrDisposed)
                {
                    _launchPage.SetLaunchBusy(true, p.Status, p.Percent);
                }
            });

            var result = await _standaloneClientService.MigrateStandaloneToSafePathAsync(
                oldDir,
                safeDir,
                progress,
                _formCts.Token);

            if (!result.Success)
            {
                AppendLog($"[错误] 迁移到纯英文目录失败：{result.Message}");
                MessageBox.Show(this, result.Message, "迁移失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            AppendLog($"[成功] {result.Message}");
            _launchPage.SetLaunchBusy(true, "正在为新目录补齐启动插件并准备就绪...", 98);
            GameInstallInfo migratedInfo = _locator.InspectGameDirectory(result.TargetDirectory, "独立分轨客户端");
            migratedInfo = EnsureStandaloneClientReady(
                migratedInfo,
                preferredMode: _launchPage.SelectedMode,
                preferredPlayerName: _launchPage.PlayerNameInput,
                preferredCustomUrl: _launchPage.CustomServerUrl,
                preferredUnlockAll: _launchPage.UnlockEverything,
                preferredAcceptServerMods: _launchPage.AcceptServerMods);
            SetGameInstall(migratedInfo);

            MessageBox.Show(
                this,
                $"{result.Message}\n\n新目录：{result.TargetDirectory}\n现在直接点击「启动游戏」即可正常游玩！",
                "迁移完成",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return true;
        }
        catch (OperationCanceledException)
        {
            AppendLog("[信息] 已取消目录迁移操作。");
            return false;
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 迁移到纯英文目录异常：{ex.Message}");
            MessageBox.Show(this, $"迁移过程中发生错误：\n{ex.Message}", "迁移失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        finally
        {
            _isLaunching = false;
            if (!IsClosingOrDisposed)
            {
                _launchPage.SetLaunchBusy(false, "准备就绪", 0);
            }
            RefreshGameInstallSnapshotQuietly();
        }
    }

    private async Task HandleNonAsciiPathBeforeLaunchAsync()
    {
        if (_gameInstall == null || IsClosingOrDisposed) return;

        string safeDir = StandaloneClientService.ResolveSafeStandaloneDirectory();
        GameInstallInfo? steamOfficial = _locator.LocateOfficialInstall(_gameInstall.StandaloneManifest?.SyncedFromDirectory);
        bool hasSafeSteam = steamOfficial != null && steamOfficial.IsValidGameInstall && !steamOfficial.HasNonAsciiPath;

        var btnMigrate = new TaskDialogButton("一键迁移到英文目录（推荐）");
        TaskDialogButton? btnSwitchSteam = hasSafeSteam ? new TaskDialogButton("切回 Steam 官方目录") : null;
        var btnBrowse = new TaskDialogButton("手动选择其他英文目录");
        var btnCancel = new TaskDialogButton("暂不启动");

        string body =
            $"当前游戏目录：\n{_gameInstall.GameDirectory}\n\n" +
            "游戏客户端必须放在纯英文文件夹路径下，路径含中文或特殊字符会导致进入游戏时连接异常。\n\n" +
            $"• 推荐：一键迁移到纯英文目录（{safeDir}），会自动完整保留玩家昵称、游戏设置与本地 Mod。";
        if (hasSafeSteam)
        {
            body += $"\n• 或者：直接切回本机 Steam 官方目录（{steamOfficial!.GameDirectory}）。";
        }

        var dlgPage = new TaskDialogPage
        {
            Caption = "游戏目录包含中文字符 — 请先处理",
            Heading = "当前游戏目录路径包含中文或特殊字符，直接启动将无法正常进游戏",
            Text = body,
            Icon = TaskDialogIcon.Warning,
            DefaultButton = btnMigrate,
            AllowCancel = true,
            Buttons = { btnMigrate }
        };
        if (btnSwitchSteam != null)
        {
            dlgPage.Buttons.Add(btnSwitchSteam);
        }
        dlgPage.Buttons.Add(btnBrowse);
        dlgPage.Buttons.Add(btnCancel);

        TaskDialogButton clicked = TaskDialog.ShowDialog(this, dlgPage);
        if (IsClosingOrDisposed) return;

        if (clicked == btnMigrate)
        {
            await MigrateCurrentClientToSafeAsciiAsync(safeDir);
        }
        else if (btnSwitchSteam != null && clicked == btnSwitchSteam)
        {
            SetGameInstall(steamOfficial);
            AppendLog($"[目录切换] 启动拦截引导用户切回 Steam 官方目录：{steamOfficial!.GameDirectory}");
            _launchPage.SetLaunchBusy(false, $"已切回 Steam 官方目录：{steamOfficial.GameDirectory}", 100);
            MessageBox.Show(
                this,
                $"已切回 Steam 官方目录：\n{steamOfficial.GameDirectory}\n\n现在再次点击「启动游戏」即可正常进入。",
                "已切回官方目录",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        else if (clicked == btnBrowse)
        {
            BrowseGameDirectory();
        }
    }

    private void ShowSponsorDialog()
    {
        using var dialog = new SponsorDialog(group =>
        {
            AppendLog($"[信息] 已复制大盗扎 QQ 交流群号：{group}");
        });
        dialog.ShowDialog(this);
    }

    private void CopyQqGroupToClipboard(bool showDialogFeedback)
    {
        const string groupNumber = SponsorDialog.QqGroupNumber;
        bool copied = false;
        try
        {
            Clipboard.SetText(groupNumber);
            copied = true;
            AppendLog($"[信息] 已复制大盗扎 QQ 交流群号：{groupNumber}");

            _btnSidebarQqGroup.Variant = GoldButtonVariant.SuccessGreen;
            _btnSidebarQqGroup.Text = $"✓ 已复制 {groupNumber}";
            _qqCopyResetTimer.Stop();
            _qqCopyResetTimer.Start();
        }
        catch (Exception ex)
        {
            AppendLog($"[警告] 复制 QQ 群号失败：{ex.Message}");
        }

        bool launched = SponsorDialog.TryOpenQqGroupJoinUrl();
        if (launched)
        {
            AppendLog($"[信息] 已唤起【大盗扎交流群】加群页面：{SponsorDialog.QqGroupJoinUrl}");
        }

        if (showDialogFeedback)
        {
            string tipBody = copied
                ? (launched
                    ? $"已复制 QQ 交流群号：{groupNumber}，并正在为您打开【大盗扎交流群】一键加群页面。\n\n若浏览器未弹出，可直接在 QQ 中搜索群号 {groupNumber} 加入！"
                    : $"已复制 QQ 交流群号：{groupNumber}。\n\n欢迎在 QQ 中搜索加入【大盗扎交流群】，一起交流构筑玩法、Mod 创作与反馈问题！")
                : (launched
                    ? $"正在为您打开【大盗扎交流群】一键加群页面（群号：{groupNumber}）。"
                    : $"未能写入系统剪贴板，请手动搜索 QQ 交流群号：{groupNumber}（大盗扎交流群）。");

            MessageBox.Show(
                this,
                tipBody,
                "大盗扎 QQ 交流群",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
    }

    private async Task InitializeOnStartupAsync()
    {
        if (IsClosingOrDisposed) return;
        try
        {
            AppendLog($"[信息] 大盗扎启动器 v{LauncherConstants.HubVersion} 已就绪（适配官方正式版 21.x · 支持独立客户端分轨）。");
            _preferences = _configService.LoadHubPreferences();
            _launchPage.SetAutoSyncCloudSaveChecked(_preferences.AutoSyncCloudSave);
            _perfPage.LoadOptions(_preferences.PerformanceOptions);

            LocateGame(forceFullScan: false);
            RefreshSaveDirectoryDisplay();
            await RefreshAllServerProbesAsync();
            _ = ProbeCloudSaveNewerSilentlyAsync();
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 启动初始化异常：{ex.Message}");
            }
        }
    }

    private void LocateGame(bool forceFullScan)
    {
        string? preferred = _preferences.LastGameDirectory;
        if (forceFullScan)
        {
            // 若用户已选目录有效且为纯英文路径，点「自动探测」继续尊重当前选择（防止已切回 Steam 被拉回独立端）；
            // 若原目录缺失、无效或包含中文字符，则清除记忆执行全盘扫描，帮用户找回健康的纯英文目录。
            if (string.IsNullOrWhiteSpace(preferred)
                || StandaloneClientService.HasNonAsciiPath(preferred)
                || !_locator.InspectGameDirectory(preferred, "上次记住的路径").IsValidGameInstall)
            {
                preferred = null;
            }
        }

        GameInstallInfo? located = _locator.AutoLocate(preferred);
        SetGameInstall(located);
    }

    private void BrowseGameDirectory()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "请选择包含 TheBazaar.exe 的《The Bazaar》游戏安装目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };

        if (_gameInstall != null && Directory.Exists(_gameInstall.GameDirectory))
        {
            dlg.InitialDirectory = _gameInstall.GameDirectory;
        }

        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            GameInstallInfo info = _locator.InspectGameDirectory(dlg.SelectedPath, "手动选择");
            SetGameInstall(info);
            if (!info.IsValidGameInstall)
            {
                MessageBox.Show(
                    this,
                    "所选目录中未检测到 TheBazaar.exe 或 TheBazaar_Data\\Managed，请确认是否选择了正确的游戏根目录。",
                    "目录校验未通过",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
            else if (info.HasNonAsciiPath)
            {
                MessageBox.Show(
                    this,
                    "所选目录路径包含中文或特殊字符，可能导致无法正常进游戏。\n\n建议改选纯英文路径，或点击「一键迁到英文目录 / 创建英文独立端」自动部署到纯英文目录。",
                    "路径包含中文字符提醒",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
    }

    /// <summary>
    /// 独立客户端加载/创建/导入后的自动就绪收口：
    /// 1. 检测到插件缺失或旧版时，自动将启动器随附 payload/ 同步部署进独立目录；
    /// 2. 非「纯净官方原版」模式下自动将 BypassSteam = true 与 doorstop 启用状态落盘，
    ///    使启动器当场变绿就绪，彻底杜绝进游戏 91% 弹窗要求 Steam 验证。
    /// </summary>
    private GameInstallInfo EnsureStandaloneClientReady(
        GameInstallInfo info,
        ServerMode? preferredMode = null,
        string? preferredPlayerName = null,
        string? preferredCustomUrl = null,
        bool? preferredUnlockAll = null,
        bool? preferredAcceptServerMods = null)
    {
        if (!info.IsValidGameInstall || !info.IsIsolatedStandalone)
        {
            return info;
        }

        if (!info.IsBepInExReady || info.IsPluginOutdated)
        {
            _standaloneClientService.DeployBundledPayloadToGameDirectory(info.GameDirectory, log: AppendLog);
            info = _locator.InspectGameDirectory(info.GameDirectory, info.SourceHint);
        }

        try
        {
            string cfgPath = LauncherConfigService.GetLauncherConfigPath(info.GameDirectory);
            bool cfgExists = File.Exists(cfgPath);
            LauncherConfigSnapshot snap = _configService.ReadSnapshot(info.GameDirectory, _preset);
            ServerMode targetMode = preferredMode.HasValue
                ? (preferredMode.Value == ServerMode.PureOfficial ? _preset.DefaultMode : preferredMode.Value)
                : (cfgExists
                    ? snap.InferServerMode(_preset, _standaloneHost.ActivePort)
                    : (_preferences.SelectedMode == ServerMode.PureOfficial ? _preset.DefaultMode : _preferences.SelectedMode));

            if (targetMode != ServerMode.PureOfficial)
            {
                bool doorstopDisabled = LauncherConfigService.ReadDoorstopEnabled(info.GameDirectory) == false;
                bool needWrite = preferredMode.HasValue || !cfgExists || !snap.BypassSteam || doorstopDisabled;
                if (needWrite)
                {
                    string effectiveCustomUrl = !string.IsNullOrWhiteSpace(preferredCustomUrl)
                        ? preferredCustomUrl
                        : (!string.IsNullOrWhiteSpace(_preferences.CustomServerUrl)
                            ? _preferences.CustomServerUrl
                            : snap.ServerBase);
                    if (targetMode == ServerMode.CustomServer && string.IsNullOrWhiteSpace(effectiveCustomUrl))
                    {
                        targetMode = _preset.DefaultMode;
                    }

                    string effectiveName = !string.IsNullOrWhiteSpace(snap.EffectivePlayerName)
                        ? snap.EffectivePlayerName
                        : (preferredPlayerName ?? string.Empty);

                    _configService.ApplyServerAndPlayerSettings(
                        info.GameDirectory,
                        targetMode,
                        effectiveCustomUrl,
                        effectiveName,
                        bypassSteam: true,
                        unlockEverything: preferredUnlockAll ?? snap.UnlockEverything,
                        acceptServerMods: preferredAcceptServerMods ?? snap.AcceptServerMods,
                        preset: _preset,
                        localStandaloneBaseUrl: _standaloneHost.ActiveBaseUrl,
                        log: AppendLog);
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[警告] 自动准备独立客户端免 Steam 配置时跳过：{ex.Message}");
        }

        return info;
    }

    private void SetGameInstall(GameInstallInfo? info)
    {
        if (info != null && info.IsValidGameInstall && info.IsIsolatedStandalone && !info.HasNonAsciiPath)
        {
            info = EnsureStandaloneClientReady(info);
        }

        _gameInstall = info;
        _launchPage.SetGameInstallInfo(info);

        if (info != null && info.IsValidGameInstall)
        {
            _preferences.LastGameDirectory = info.GameDirectory;
            SavePreferencesQuietly();

            LauncherConfigSnapshot snap = _configService.ReadSnapshot(info.GameDirectory, _preset);
            _launchPage.ApplySnapshotToInputs(snap, _preferences);
            SyncLauncherPerfFromCfgIfPresent(info.GameDirectory);
            BackupManifest manifest = _perfService.LoadBackupManifest(info.GameDirectory);
            _perfPage.UpdateBackupBanner(info.GameDirectory, manifest);
            RefreshActivePresetAndSyncToGame(info.GameDirectory);

            if (info.HasNonAsciiPath)
            {
                AppendLog($"[警告] 当前游戏目录路径包含中文或特殊字符：{info.GameDirectory}，请一键迁到纯英文目录或切回 Steam 官方目录。");
            }
            else
            {
                AppendLog($"[成功] 已定位游戏目录：{info.GameDirectory}（{info.SourceHint}）");
            }
        }
        else
        {
            _perfPage.UpdateBackupBanner(null, null);
            AppendLog("[警告] 未自动探测到《The Bazaar》安装目录，请手动选择目录。");
        }

        UpdateGlobalStatusSummary();
    }

    /// <summary>
    /// 在增量同步或启动流程结束后静默重检游戏目录中的插件版本，仅更新卡片、顶栏、侧边栏与诊断页展示，
    /// 绝不覆盖用户尚未保存的界面输入项。
    /// </summary>
    private void RefreshGameInstallSnapshotQuietly()
    {
        if (IsClosingOrDisposed || _gameInstall == null || string.IsNullOrWhiteSpace(_gameInstall.GameDirectory))
        {
            return;
        }

        try
        {
            GameInstallInfo refreshed = _locator.InspectGameDirectory(_gameInstall.GameDirectory, _gameInstall.SourceHint);
            _gameInstall = refreshed;
            _launchPage.SetGameInstallInfo(refreshed);
            UpdateGlobalStatusSummary();
        }
        catch
        {
            // 静默重检失败不打断主流程
        }
    }

    /// <summary>
    /// 从游戏目录现有 local.thebazaar.bazaarlauncher.cfg 的 [Performance] 段反向同步玩家在局内 F8 或手动修改的帧率/性能偏好，
    /// 避免启动器沿用旧 hub-settings.json 中的 60 FPS 默认值在每次启动时静默覆写玩家设置。
    /// </summary>
    private void SyncLauncherPerfFromCfgIfPresent(string gameDir)
    {
        try
        {
            string cfgPath = Path.Combine(gameDir, LauncherConstants.LauncherCfgRelativePath);
            if (!File.Exists(cfgPath)) return;

            IniDocument doc = IniDocument.LoadOrEmpty(cfgPath);
            PerformanceTuningOptions opts = _preferences.PerformanceOptions ?? PerformanceTuningOptions.CreateRecommended();
            bool changed = false;

            string? fgRaw = doc.GetValue("Performance", "MaxForegroundFps");
            if (!string.IsNullOrWhiteSpace(fgRaw) && int.TryParse(fgRaw.Trim(), out int fgVal))
            {
                int clampedFg = Math.Clamp(fgVal, 0, 240);
                if (opts.MaxForegroundFps != clampedFg)
                {
                    opts.MaxForegroundFps = clampedFg;
                    changed = true;
                }
            }

            string? bgRaw = doc.GetValue("Performance", "BackgroundFps");
            if (!string.IsNullOrWhiteSpace(bgRaw) && int.TryParse(bgRaw.Trim(), out int bgVal))
            {
                int clampedBg = Math.Clamp(bgVal, 0, 120);
                if (opts.BackgroundFps != clampedBg)
                {
                    opts.BackgroundFps = clampedBg;
                    changed = true;
                }
            }

            string? lazyRaw = doc.GetValue("Performance", "LazyLoadCosmetics");
            if (!string.IsNullOrWhiteSpace(lazyRaw) && bool.TryParse(lazyRaw.Trim(), out bool lazyVal))
            {
                if (opts.LazyLoadCosmetics != lazyVal)
                {
                    opts.LazyLoadCosmetics = lazyVal;
                    changed = true;
                }
            }

            string? vfxRaw = doc.GetValue("Performance", "ReduceHighConcurrencyVfx");
            if (!string.IsNullOrWhiteSpace(vfxRaw) && bool.TryParse(vfxRaw.Trim(), out bool vfxVal))
            {
                if (opts.ReduceHighConcurrencyVfx != vfxVal)
                {
                    opts.ReduceHighConcurrencyVfx = vfxVal;
                    changed = true;
                }
            }

            if (changed)
            {
                _preferences.PerformanceOptions = opts;
                _perfPage.LoadOptions(opts);
                SavePreferencesQuietly();
            }
            _perfOptionsEditedInHub = false;
        }
        catch
        {
            // 反向同步失败不影响正常定位或启动流程
        }
    }

    private string ResolveActiveServerBase(ServerMode? modeOverride = null) =>
        LauncherConfigService.ResolveServerBase(
            modeOverride ?? _launchPage.SelectedMode,
            _launchPage.CustomServerUrl,
            _preset,
            _standaloneHost.ActiveBaseUrl);

    private async Task RefreshAllServerProbesAsync()
    {
        if (_isProbing || IsClosingOrDisposed) return;
        _isProbing = true;
        CancellationToken ct = _formCts.Token;
        _launchPage.SetProbingState(true);
        try
        {
            string customUrl = _launchPage.CustomServerUrl;
            string localUrl = _standaloneHost.ActiveBaseUrl;
            Task<ServerProbeResult>? tPreset = _preset.HasPresetRemote
                ? _probeService.ProbeAsync(_preset.PresetRemoteUrl, ct)
                : null;
            Task<ServerProbeResult> tLocal = _probeService.ProbeAsync(localUrl, ct);
            Task<ServerProbeResult> tCustom = string.IsNullOrWhiteSpace(customUrl)
                ? Task.FromResult(new ServerProbeResult { StatusMessage = "未填写自定义地址" })
                : _probeService.ProbeAsync(customUrl, ct);

            if (tPreset != null)
            {
                await Task.WhenAll(tPreset, tLocal, tCustom);
                if (IsClosingOrDisposed) return;
                _probeResults[ServerMode.PresetRemote] = tPreset.Result;
                _launchPage.UpdateServerProbeResult(ServerMode.PresetRemote, tPreset.Result);
            }
            else
            {
                await Task.WhenAll(tLocal, tCustom);
                if (IsClosingOrDisposed) return;
            }

            _probeResults[ServerMode.LocalStandalone] = tLocal.Result;
            _probeResults[ServerMode.CustomServer] = tCustom.Result;

            _launchPage.UpdateLocalStandaloneEndpoint(_standaloneHost.ActivePort, _standaloneHost.IsPortFallbackActive);
            _launchPage.UpdateServerProbeResult(ServerMode.LocalStandalone, tLocal.Result);
            _launchPage.UpdateServerProbeResult(ServerMode.CustomServer, tCustom.Result);

            UpdateGlobalStatusSummary();
            string localTag = _standaloneHost.IsPortFallbackActive
                ? $"本地单机(已避让→127.0.0.1:{_standaloneHost.ActivePort})"
                : "本地单机";
            if (tPreset != null)
            {
                AppendLog($"[测速] {_preset.PresetRemoteName}：{tPreset.Result.StatusMessage} ｜ {localTag}：{tLocal.Result.StatusMessage}");
            }
            else
            {
                AppendLog($"[测速] {localTag}：{tLocal.Result.StatusMessage} ｜ 自定义服：{tCustom.Result.StatusMessage}");
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[警告] 服务器测速异常：{ex.Message}");
            }
        }
        finally
        {
            _isProbing = false;
            if (!IsClosingOrDisposed)
            {
                _launchPage.SetProbingState(false);
            }
        }
    }

    private async Task ToggleStandaloneServerAsync()
    {
        if (_isTogglingStandalone || IsClosingOrDisposed) return;
        _isTogglingStandalone = true;
        CancellationToken ct = _formCts.Token;
        try
        {
            if (_standaloneHost.IsManagedServerRunning)
            {
                _standaloneHost.StopManagedServer(AppendLog);
                _launchPage.SetLaunchBusy(false, "已停止本地托管单机服务端，存档已安全保存。", 0);
            }
            else
            {
                _launchPage.SetLaunchBusy(false, "正在拉起本地单机服务端并等待就绪...", 40);
                (bool ready, string msg) = await _standaloneHost.EnsureStartedAsync(
                    StandaloneServerHost.DefaultStandalonePort,
                    AppendLog,
                    ct,
                    _gameInstall?.GameDirectory);
                if (IsClosingOrDisposed) return;
                _launchPage.SetLaunchBusy(false, msg, ready ? 100 : 0);
                if (ready && _launchPage.SelectedMode == ServerMode.LocalStandalone && _gameInstall?.IsValidGameInstall == true)
                {
                    // 发生端口避让时立即把新 ActiveBaseUrl 同步落盘到客户端配置
                    SaveClientConfigFromUi(showFeedback: false);
                }
                if (!ready)
                {
                    MessageBox.Show(this, msg, "本地单机服务端启动失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }

            RefreshStandaloneStatusUi();
            await RefreshAllServerProbesAsync();
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 切换本地单机服失败：{ex.Message}");
                MessageBox.Show(this, $"操作失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isTogglingStandalone = false;
        }
    }

    private void RefreshStandaloneStatusUi()
    {
        if (IsClosingOrDisposed) return;
        _launchPage.SetStandaloneServerRunning(_standaloneHost.IsManagedServerRunning);
        _launchPage.UpdateLocalStandaloneEndpoint(_standaloneHost.ActivePort, _standaloneHost.IsPortFallbackActive);
        RefreshSaveDirectoryDisplay();
        UpdateGlobalStatusSummary();
    }

    /// <summary>
    /// 模式切换后立即在后台原子落盘：
    /// - 切到纯净官方原版：立刻写入 BazaarLauncher.cfg（Enabled=false, BypassSteam=false）、
    ///   doorstop_config.ini（enabled=false）并移除 BepInEx\patchers\BazaarPerfPreloader.dll；
    /// - 切回任意自建服模式：立刻恢复 doorstop_config.ini（enabled=true）、补回预加载器并同步配置。
    /// </summary>
    private async Task PersistModeSwitchInBackgroundAsync(ServerMode mode)
    {
        if (IsClosingOrDisposed || _gameInstall == null || !_gameInstall.IsValidGameInstall)
        {
            return;
        }

        string gameDir = _gameInstall.GameDirectory;
        bool isIsolatedStandalone = _gameInstall.IsIsolatedStandalone;
        bool needsPayloadDeploy = isIsolatedStandalone
            && mode != ServerMode.PureOfficial
            && (!_gameInstall.IsBepInExReady || _gameInstall.IsPluginOutdated);
        string customUrl = _launchPage.CustomServerUrl;
        string playerName = _launchPage.PlayerNameInput;
        bool bypassSteam = StandaloneClientService.ShouldForceBypassSteam(isIsolatedStandalone, mode)
            ? true
            : _launchPage.BypassSteam;
        bool unlockEverything = _launchPage.UnlockEverything;
        bool acceptServerMods = _launchPage.AcceptServerMods;
        string localBase = _standaloneHost.ActiveBaseUrl;

        bool lockAcquired = false;
        try
        {
            await _modePersistLock.WaitAsync(_formCts.Token);
            lockAcquired = true;

            await Task.Run(() =>
            {
                if (needsPayloadDeploy)
                {
                    _standaloneClientService.DeployBundledPayloadToGameDirectory(gameDir, log: AppendLog);
                }

                if (mode == ServerMode.CustomServer && string.IsNullOrWhiteSpace(customUrl))
                {
                    LauncherConfigService.SetDoorstopEnabled(gameDir, enabled: true, log: AppendLog);
                    PerformanceTunerService.SyncPreloaderIfAvailable(gameDir, AppendLog);
                    if (isIsolatedStandalone)
                    {
                        string cfgPath = LauncherConfigService.GetLauncherConfigPath(gameDir);
                        if (File.Exists(cfgPath))
                        {
                            IniDocument doc = IniDocument.LoadOrEmpty(cfgPath);
                            doc.SetValue("General", "BypassSteam", "true");
                            doc.SaveAtomic(cfgPath);
                        }
                    }
                    return;
                }

                _configService.ApplyServerAndPlayerSettings(
                    gameDir,
                    mode,
                    customUrl,
                    playerName,
                    bypassSteam: bypassSteam,
                    unlockEverything: unlockEverything,
                    acceptServerMods: acceptServerMods,
                    preset: _preset,
                    localStandaloneBaseUrl: localBase,
                    log: AppendLog);
            }, _formCts.Token);

            if (!IsClosingOrDisposed)
            {
                if (needsPayloadDeploy)
                {
                    RefreshGameInstallSnapshotQuietly();
                }
                string summary = mode == ServerMode.PureOfficial
                    ? "[纯净官方] 已实时原子落盘：Enabled = false、BypassSteam = false、doorstop_config.ini enabled = false，并已清理预加载器，可直接通过 Steam 启动官方正式服。"
                    : $"[模式切换] 已实时原子落盘至「{FormatModeName(mode)}」，doorstop_config.ini 已恢复 enabled = true。";
                AppendLog(summary);
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[警告] 模式切换实时落盘失败：{ex.Message}");
            }
        }
        finally
        {
            if (lockAcquired)
            {
                try { _modePersistLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private bool SaveClientConfigFromUi(bool showFeedback)
    {
        if (_gameInstall == null || !_gameInstall.IsValidGameInstall)
        {
            if (showFeedback)
            {
                MessageBox.Show(this, "请先定位有效的《The Bazaar》游戏目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return false;
        }

        try
        {
            ServerMode mode = _launchPage.SelectedMode;
            string customUrl = _launchPage.CustomServerUrl;
            string playerName = _launchPage.PlayerNameInput;
            bool effectiveBypassSteam = StandaloneClientService.ShouldForceBypassSteam(_gameInstall.IsIsolatedStandalone, mode)
                ? true
                : _launchPage.BypassSteam;

            LauncherConfigSnapshot snap = _configService.ApplyServerAndPlayerSettings(
                _gameInstall.GameDirectory,
                mode,
                customUrl,
                playerName,
                bypassSteam: effectiveBypassSteam,
                unlockEverything: _launchPage.UnlockEverything,
                acceptServerMods: _launchPage.AcceptServerMods,
                preset: _preset,
                localStandaloneBaseUrl: _standaloneHost.ActiveBaseUrl,
                log: AppendLog);

            _preferences.SelectedMode = mode;
            if (!string.IsNullOrWhiteSpace(customUrl))
            {
                string normalizedCustom = LauncherConfigService.NormalizeServerUrl(customUrl);
                _preferences.CustomServerUrl = normalizedCustom;
                _preferences.SavedCustomServers ??= new List<string>();
                if (!_preferences.SavedCustomServers.Any(s => string.Equals(s, normalizedCustom, StringComparison.OrdinalIgnoreCase)))
                {
                    _preferences.SavedCustomServers.Insert(0, normalizedCustom);
                    if (_preferences.SavedCustomServers.Count > 12)
                    {
                        _preferences.SavedCustomServers.RemoveRange(12, _preferences.SavedCustomServers.Count - 12);
                    }
                }
                _launchPage.UpdateSavedServerDropdown(_preferences.SavedCustomServers, normalizedCustom);
            }
            _preferences.AutoSyncBeforeLaunch = _launchPage.AutoSyncBeforeLaunch;
            _preferences.AutoSyncCloudSave = _launchPage.AutoSyncCloudSave;
            _preferences.RememberedSelfHostedBypassSteam = _launchPage.RememberedSelfHostedBypassSteam;
            _preferences.PerformanceOptions = _perfPage.CollectOptions();
            SavePreferencesQuietly();

            UpdateGlobalStatusSummary();
            AppendLog($"[成功] 配置已保存：模式={FormatModeName(mode)}，地址={snap.ServerBase}，昵称={snap.EffectivePlayerName}，接收服务器 Mod={(snap.AcceptServerMods ? "开" : "关")}");

            if (showFeedback)
            {
                _launchPage.SetLaunchBusy(false, $"配置已保存（昵称：{snap.EffectivePlayerName}，模式：{FormatModeName(mode)}）。", 100);
            }

            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 保存配置失败：{ex.Message}");
            if (showFeedback)
            {
                MessageBox.Show(this, $"保存配置失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return false;
        }
    }

    private async Task LaunchWorkflowAsync()
    {
        if (_isLaunching || IsClosingOrDisposed) return;

        // 严禁放行进入含中文或特殊字符路径（非纯净官方原版）：弹窗提供一键迁移英文目录或切回 Steam 官方目录
        if (_gameInstall != null
            && _gameInstall.IsValidGameInstall
            && _gameInstall.HasNonAsciiPath
            && _launchPage.SelectedMode != ServerMode.PureOfficial)
        {
            await HandleNonAsciiPathBeforeLaunchAsync();
            return;
        }

        // 等待可能尚未完成的模式切换后台落盘，避免与本次启动前写盘发生文件并发竞态
        await _modePersistLock.WaitAsync(_formCts.Token);
        bool saved;
        try
        {
            if (_gameInstall?.IsValidGameInstall == true
                && _gameInstall.IsIsolatedStandalone
                && !_gameInstall.HasNonAsciiPath
                && _launchPage.SelectedMode != ServerMode.PureOfficial
                && (!_gameInstall.IsBepInExReady || _gameInstall.IsPluginOutdated))
            {
                _standaloneClientService.DeployBundledPayloadToGameDirectory(_gameInstall.GameDirectory, log: AppendLog);
                RefreshGameInstallSnapshotQuietly();
            }
            saved = SaveClientConfigFromUi(showFeedback: false);
        }
        finally
        {
            try { _modePersistLock.Release(); } catch (ObjectDisposedException) { }
        }

        if (!saved)
        {
            MessageBox.Show(this, "请先在下方定位有效的《The Bazaar》游戏安装目录。", "无法启动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (_gameInstall!.HasNonAsciiPath && _launchPage.SelectedMode != ServerMode.PureOfficial)
        {
            await HandleNonAsciiPathBeforeLaunchAsync();
            return;
        }

        _isLaunching = true;
        try
        {
            ServerMode mode = _launchPage.SelectedMode;
            string gameDir = _gameInstall!.GameDirectory;
            string serverBase = ResolveActiveServerBase(mode);
            // 若用户本次未在 Hub 性能页主动改动调优项，启动前先反向同步游戏 .cfg 现有 [Performance] 偏好（如局内 F8 改过的帧率上限），防止静默覆写
            if (!_perfOptionsEditedInHub)
            {
                SyncLauncherPerfFromCfgIfPresent(gameDir);
            }
            PerformanceTuningOptions perfOptions = _perfPage.CollectOptions();

            if (mode == ServerMode.LocalStandalone)
            {
                _launchPage.SetLaunchBusy(true, "正在拉起本地单机服务端并等待就绪...", 20);
                (bool ready, string msg) = await _standaloneHost.EnsureStartedAsync(
                    StandaloneServerHost.DefaultStandalonePort,
                    AppendLog,
                    _formCts.Token,
                    gameDir);
                if (IsClosingOrDisposed) return;
                RefreshStandaloneStatusUi();
                if (!ready)
                {
                    _launchPage.SetLaunchBusy(false, msg, 0);
                    MessageBox.Show(this, msg, "单机服务端启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                // 若单机服触发了 8080 端口自动避让，立即将最新 ActiveBaseUrl 落盘至客户端 .cfg 并用于后续增量同步
                string resolvedLocalBase = _standaloneHost.ActiveBaseUrl;
                if (!string.Equals(serverBase, resolvedLocalBase, StringComparison.OrdinalIgnoreCase))
                {
                    serverBase = resolvedLocalBase;
                    SaveClientConfigFromUi(showFeedback: false);
                    AppendLog($"[单机服] 已自动避让 8080 占用 → 客户端配置已切换为 {serverBase}。");
                }
            }

            if (mode != ServerMode.PureOfficial && _launchPage.AutoSyncBeforeLaunch && !string.IsNullOrWhiteSpace(serverBase))
            {
                while (true)
                {
                    _launchPage.SetLaunchBusy(true, "正在连接服务端检查插件与 Mod 同步清单...", 35);
                    var progress = new Progress<SyncProgress>(p =>
                    {
                        if (IsClosingOrDisposed) return;
                        int mapped = 35 + (int)(p.Percent * 0.5);
                        _launchPage.SetLaunchBusy(true, p.Message, Math.Clamp(mapped, 35, 88));
                    });

                    UpdateSyncReport syncReport = await _syncService.SyncAsync(
                        gameDir,
                        serverBase,
                        applyDownloads: true,
                        progress: progress,
                        log: AppendLog,
                        cancellationToken: _formCts.Token);
                    if (IsClosingOrDisposed) return;
                    _syncPage.RenderReport(syncReport);
                    RefreshActivePresetAndSyncToGame(gameDir, serverBase);
                    RefreshGameInstallSnapshotQuietly();

                    LaunchGateAction gate = LaunchSyncGate.Evaluate(syncReport);
                    if (gate == LaunchGateAction.AllowLaunch)
                    {
                        break;
                    }

                    if (gate == LaunchGateAction.BlockRunningGame)
                    {
                        _launchPage.SetLaunchBusy(false, syncReport.SummaryMessage, 0);
                        MessageBox.Show(
                            this,
                            "检测到《The Bazaar》客户端（TheBazaar.exe）正在运行，无法安全更新核心插件。\n\n请先完全关闭游戏窗口后再重新点击启动。",
                            "核心更新已拦截（游戏运行中）",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);
                        return;
                    }

                    if (gate == LaunchGateAction.BlockCoreFailure)
                    {
                        _launchPage.SetLaunchBusy(false, "核心插件更新失败，已暂停启动等待确认。", 0);
                        string detail = syncReport.Errors.Count > 0
                            ? string.Join("\n• ", syncReport.Errors.Take(4))
                            : syncReport.SummaryMessage;
                        string rollbackNote = syncReport.RolledBackAtomicGroups.Count > 0
                            ? $"\n\n已自动原子回滚组件组：{string.Join(", ", syncReport.RolledBackAtomicGroups)}（本地版本保持完整一致）。"
                            : string.Empty;

                        var btnCancel = new TaskDialogButton("取消启动（推荐）");
                        var btnRetry = new TaskDialogButton("重新尝试同步");
                        var btnIgnore = new TaskDialogButton("忽略风险，使用当前本地版本启动");

                        var dlgPage = new TaskDialogPage
                        {
                            Caption = "核心插件更新失败 — 已阻断启动",
                            Heading = "核心插件同步未成功，继续启动可能导致客户端与服务端不兼容",
                            Text = $"失败原因：\n• {detail}{rollbackNote}",
                            Icon = TaskDialogIcon.Warning,
                            DefaultButton = btnCancel,
                            AllowCancel = true,
                            Buttons = { btnCancel, btnRetry, btnIgnore }
                        };

                        TaskDialogButton clicked = TaskDialog.ShowDialog(this, dlgPage);
                        if (IsClosingOrDisposed) return;
                        if (clicked == btnRetry)
                        {
                            AppendLog("[同步] 用户选择重新尝试同步核心插件...");
                            continue;
                        }

                        if (clicked == btnIgnore)
                        {
                            AppendLog("[警告] 用户选择忽略核心插件同步失败风险，使用当前本地版本继续启动游戏。");
                            break;
                        }

                        AppendLog("[同步] 用户已取消本次启动。");
                        return;
                    }

                    if (gate == LaunchGateAction.WarnNonCoreFailure)
                    {
                        string detail = syncReport.Errors.Count > 0
                            ? string.Join("\n• ", syncReport.Errors.Take(4))
                            : syncReport.SummaryMessage;
                        DialogResult choice = MessageBox.Show(
                            this,
                            $"部分非核心资源（Mod 贴图或汉化词典）同步失败，核心插件未受影响：\n• {detail}\n\n是否仍继续启动游戏？",
                            "非核心资源同步警告",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Warning,
                            MessageBoxDefaultButton.Button2);
                        if (IsClosingOrDisposed) return;
                        if (choice != DialogResult.Yes)
                        {
                            _launchPage.SetLaunchBusy(false, "已取消启动，可在「插件与 Mod 同步」页排查失败资源。", 0);
                            return;
                        }
                        break;
                    }
                }
            }

            if (mode != ServerMode.PureOfficial)
            {
                _launchPage.SetLaunchBusy(true, "正在校验本地性能调优配置...", 91);
                PerformanceOperationResult autoPerf = await _perfService.EnsureAppliedIfNeededAsync(gameDir, perfOptions, AppendLog);
                if (IsClosingOrDisposed) return;
                if (autoPerf.BackedUpFiles.Count > 0 || autoPerf.AppliedItems.Count > 0)
                {
                    BackupManifest manifest = _perfService.LoadBackupManifest(gameDir);
                    _perfPage.UpdateBackupBanner(gameDir, manifest);
                }

                PerformanceTunerService.SyncPreloaderIfAvailable(gameDir, AppendLog);
            }
            else
            {
                // 纯净官方原版模式：确保断开 doorstop_config.ini 与预加载器，改走 Steam 原生协议拉起，绝不裸启 TheBazaar.exe
                LauncherConfigService.SetDoorstopEnabled(gameDir, enabled: false, log: AppendLog);
                PerformanceTunerService.RemovePreloaderIfPresent(gameDir, AppendLog);

                _launchPage.SetLaunchBusy(true, "正在通过 Steam 启动纯净官方原版...", 95);
                var steamLaunch = _standaloneHost.LaunchPureOfficialViaSteam(gameDir, AppendLog);
                if (!steamLaunch.Launched)
                {
                    _launchPage.SetLaunchBusy(false, "已切换为纯净官方版，请通过 Steam 启动游戏。", 0);
                    MessageBox.Show(this, steamLaunch.Message, "Steam 拉起失败 · 请手动启动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                _launchPage.SetLaunchBusy(false, steamLaunch.Message, 100);
                AppendLog($"[成功] {steamLaunch.Message}");
                return;
            }

            if (mode != ServerMode.PureOfficial && _preferences.AutoSyncCloudSave)
            {
                bool canLaunchAfterCloudSync = await TryAutoPullCloudSaveBeforeLaunchAsync(mode, serverBase, _formCts.Token);
                if (!canLaunchAfterCloudSync || IsClosingOrDisposed)
                {
                    _launchPage.SetLaunchBusy(false, "已取消启动。", 0);
                    return;
                }
            }

            _launchPage.SetLaunchBusy(true, "正在启动《The Bazaar》客户端...", 95);
            RefreshActivePresetAndSyncToGame(gameDir, serverBase);
            string capturedServerBase = serverBase;
            ServerMode capturedMode = mode;
            Process gameProc = _standaloneHost.LaunchGameAndWatch(
                gameDir,
                perfOptions,
                stopServerOnGameExit: mode == ServerMode.LocalStandalone,
                log: AppendLog,
                beforeStopServerOnGameExitAsync: mode != ServerMode.PureOfficial
                    ? (exitCode => HandleAutoUploadCloudSaveAfterGameExitAsync(capturedMode, capturedServerBase, exitCode))
                    : null);

            string launchOk = mode == ServerMode.LocalStandalone
                ? (_preferences.AutoSyncCloudSave
                    ? $"游戏已启动（PID={gameProc.Id}），退出游戏后将自动安全同步云存档并停止单机服。"
                    : $"游戏已启动（PID={gameProc.Id}），本地单机服托管运行中，退出游戏后将自动停服。")
                : (_preferences.AutoSyncCloudSave
                    ? $"游戏已启动（PID={gameProc.Id}），退出游戏后将自动检查并同步云存档。"
                    : $"游戏已启动（PID={gameProc.Id}），祝你在大盗扎旗开得胜！");
            _launchPage.SetLaunchBusy(false, launchOk, 100);
            AppendLog($"[成功] {launchOk}");
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 启动游戏失败：{ex.Message}");
                _launchPage.SetLaunchBusy(false, $"启动失败：{ex.Message}", 0);
                MessageBox.Show(this, $"启动失败：{ex.Message}", "启动错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isLaunching = false;
            RefreshStandaloneStatusUi();
            RefreshGameInstallSnapshotQuietly();
        }
    }

    private async Task RunManualSyncAsync(bool applyDownloads)
    {
        if (_isSyncing || IsClosingOrDisposed) return;
        if (_gameInstall == null || !_gameInstall.IsValidGameInstall)
        {
            MessageBox.Show(this, "请先在「快速启动与选服」定位有效的游戏目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string serverBase = ResolveActiveServerBase();
        if (string.IsNullOrWhiteSpace(serverBase))
        {
            string modeHint = _preset.HasPresetRemote
                ? $"请先选择{_preset.PresetRemoteName}、本地单机或自定义服务器再同步。"
                : "请先选择本地单机离线版或自定义服务器再同步。";
            MessageBox.Show(this, $"当前处于「纯净官方原版」模式，{modeHint}", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _isSyncing = true;
        _syncPage.SetBusy(true, "正在连接服务端获取最新清单...", 10);
        try
        {
            var progress = new Progress<SyncProgress>(p =>
            {
                if (!IsClosingOrDisposed) _syncPage.SetBusy(true, p.Message, p.Percent);
            });
            UpdateSyncReport report = await _syncService.SyncAsync(
                _gameInstall.GameDirectory,
                serverBase,
                applyDownloads: applyDownloads,
                progress: progress,
                log: AppendLog,
                cancellationToken: _formCts.Token);
            if (IsClosingOrDisposed) return;
            _syncPage.RenderReport(report);
            RefreshActivePresetAndSyncToGame(_gameInstall.GameDirectory, serverBase);
            RefreshGameInstallSnapshotQuietly();
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 同步异常：{ex.Message}");
                _syncPage.SetBusy(false, $"同步失败：{ex.Message}", 0);
            }
        }
        finally
        {
            _isSyncing = false;
            if (!IsClosingOrDisposed)
            {
                _syncPage.SetBusy(false, "同步流程已结束，可查看上方明细。", 100);
            }
        }
    }

    private void RefreshActivePresetAndSyncToGame(string? gameDir, string? fallbackRemoteUrl = null)
    {
        try
        {
            HubPresetLoader.SyncPresetToGameAndAppData(
                gameDir,
                explicitSourcePath: null,
                fallbackRemoteUrl: fallbackRemoteUrl,
                setProcessEnvVar: true,
                log: null);
            _preset = HubPresetRegistry.Refresh();
            if (!IsClosingOrDisposed)
            {
                _diagPage.SetRemoteUploadAvailable(ResolveHubRemoteReportEndpoint() != null);
            }
        }
        catch
        {
            // 预设同步失败不阻断启动器主流程
        }
    }

    private string? ResolveServerBaseForCommunity(bool showWarningIfNone)
    {
        string serverBase = ResolveActiveServerBase();
        if (string.IsNullOrWhiteSpace(serverBase))
        {
            if (showWarningIfNone)
            {
                MessageBox.Show(this, "当前处于「纯净官方原版」模式，请先切到线上服、本地服或自定义服务器。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            return null;
        }
        return serverBase;
    }

    private async Task RefreshHubCommunityModsAsync()
    {
        if (IsClosingOrDisposed) return;
        List<HubCommunityModItem> localMods = CommunityModClient.ScanLocalInstalledMods(_gameInstall?.GameDirectory);
        string? serverBase = ResolveServerBaseForCommunity(showWarningIfNone: false);
        if (string.IsNullOrWhiteSpace(serverBase))
        {
            string localMsg = localMods.Count > 0
                ? $"纯净官方模式 · 已扫描到 {localMods.Count} 个本地 Mod（可点「删除卸载 Mod」清理本地目录）"
                : "当前为纯净原版模式，未连接自建服。";
            _syncPage.RenderCommunityMods(localMods, localMsg, localMods.Count > 0);
            _syncPage.UpdateFoilSkinsState(null, "请切换至单机或联机模式后同步全闪卡开关");
            return;
        }

        _syncPage.SetBusy(true, "正在拉取服务端与本地 Mod / 纯视觉换肤包...", 30);
        string finalStatus = "Mod 列表已刷新。";
        bool finalOk = true;
        try
        {
            var (ok, serverMods, msg) = await _communityClient.FetchListAsync(serverBase, _launchPage.PlayerNameInput, _formCts.Token);
            if (IsClosingOrDisposed) return;
            List<HubCommunityModItem> merged = CommunityModClient.MergeServerAndLocalMods(serverMods, localMods);
            finalStatus = ok
                ? $"{msg}（含本地已装 {localMods.Count} 个，纯视觉换肤包已置顶）"
                : (localMods.Count > 0 ? $"{msg} · 已展示本地 {localMods.Count} 个 Mod" : msg);
            finalOk = ok || localMods.Count > 0;
            _syncPage.RenderCommunityMods(merged, finalStatus, finalOk);
            AppendLog($"[Mod 与换肤] {finalStatus}");

            var (foilOk, foilState, foilMsg) = await _communityClient.FetchFoilSkinsAsync(serverBase, _launchPage.PlayerNameInput, _formCts.Token);
            if (!IsClosingOrDisposed)
            {
                _syncPage.UpdateFoilSkinsState(foilOk ? foilState : null, foilOk ? null : foilMsg);
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                finalStatus = $"拉取失败：{ex.Message}";
                finalOk = localMods.Count > 0;
                AppendLog($"[错误] 拉取 Mod 列表失败：{ex.Message}");
                _syncPage.RenderCommunityMods(localMods, finalStatus, finalOk);
            }
        }
        finally
        {
            if (!IsClosingOrDisposed)
            {
                _syncPage.SetBusy(false, finalStatus, finalOk ? 100 : 0);
            }
        }
    }

    private async Task DeleteHubCommunityModAsync(string modId)
    {
        if (_isTransferringMod || IsClosingOrDisposed || string.IsNullOrWhiteSpace(modId)) return;
        string? serverBase = ResolveServerBaseForCommunity(showWarningIfNone: false);
        _isTransferringMod = true;
        _syncPage.SetBusy(true, $"正在删除卸载 Mod「{modId}」...", 45);
        try
        {
            var (ok, _, _, msg) = await _communityClient.DeleteModAsync(
                serverBase,
                modId,
                _gameInstall?.GameDirectory,
                _launchPage.PlayerNameInput,
                _formCts.Token);
            if (IsClosingOrDisposed) return;
            AppendLog($"[Mod 卸载] {modId}：{msg}");
            MessageBox.Show(this, msg, ok ? "删除卸载完成" : "删除卸载提示", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            if (!IsClosingOrDisposed)
            {
                await RefreshHubCommunityModsAsync();
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 删除 Mod {modId} 异常：{ex.Message}");
                MessageBox.Show(this, $"删除 Mod 失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isTransferringMod = false;
            if (!IsClosingOrDisposed)
            {
                _syncPage.SetBusy(false, "操作已完成。", 100);
            }
        }
    }

    private async Task UpdateHubFoilSkinsAsync(bool unlockAll, bool autoEquipAll)
    {
        if (IsClosingOrDisposed) return;
        string? serverBase = ResolveServerBaseForCommunity(showWarningIfNone: false);
        if (string.IsNullOrWhiteSpace(serverBase))
        {
            _syncPage.UpdateFoilSkinsState(null, "未连接服务端，请先切至单机或联机模式");
            return;
        }
        var (ok, state, msg) = await _communityClient.UpdateFoilSkinsAsync(
            serverBase,
            _launchPage.PlayerNameInput,
            unlockAll,
            autoEquipAll,
            _formCts.Token);
        if (IsClosingOrDisposed) return;
        AppendLog($"[全闪卡开关] {msg}");
        _syncPage.UpdateFoilSkinsState(ok ? state : null, msg);
    }

    private async Task DownloadHubCommunityModAsync(string modId)
    {
        if (_isTransferringMod || IsClosingOrDisposed) return;
        if (_gameInstall == null || !_gameInstall.IsValidGameInstall)
        {
            MessageBox.Show(this, "请先在「快速启动与选服」定位有效的游戏目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string? serverBase = ResolveServerBaseForCommunity(showWarningIfNone: true);
        if (string.IsNullOrWhiteSpace(serverBase)) return;

        _isTransferringMod = true;
        _syncPage.SetBusy(true, $"正在下载 {modId}...", 40);
        try
        {
            var (ok, msg, _) = await _communityClient.DownloadToLocalAsync(serverBase, modId, _gameInstall.GameDirectory, _formCts.Token);
            if (IsClosingOrDisposed) return;
            AppendLog($"[社区 Mod] 下载 {modId}：{msg}");
            if (ok)
            {
                MessageBox.Show(this, $"{msg}\n\n以后开单机或离线也能直接用，也可以重新上传分享给别的服务器。", "下载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (!IsClosingOrDisposed)
                {
                    await RefreshHubCommunityModsAsync();
                }
            }
            else
            {
                MessageBox.Show(this, msg, "下载失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 下载 {modId} 异常：{ex.Message}");
                MessageBox.Show(this, $"下载出错：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isTransferringMod = false;
            if (!IsClosingOrDisposed)
            {
                _syncPage.SetBusy(false, "操作已完成。", 100);
            }
        }
    }

    private async Task UploadHubLocalModAsync()
    {
        if (_isTransferringMod || IsClosingOrDisposed) return;
        string? serverBase = ResolveServerBaseForCommunity(showWarningIfNone: true);
        if (string.IsNullOrWhiteSpace(serverBase)) return;

        using var ofd = new OpenFileDialog
        {
            Title = "选择要上传的 .bazaarmod.zip，或选择本地 Mod 文件夹里的 mod.json",
            Filter = "Mod 包或配置 (*.bazaarmod.zip;mod.json)|*.bazaarmod.zip;mod.json|ZIP 压缩包 (*.zip)|*.zip",
            CheckFileExists = true
        };
        if (_gameInstall?.IsValidGameInstall == true)
        {
            string localModsDir = Path.Combine(_gameInstall.GameDirectory, "BepInEx", "mods");
            if (Directory.Exists(localModsDir))
            {
                ofd.InitialDirectory = localModsDir;
            }
        }

        if (ofd.ShowDialog(this) != DialogResult.OK || IsClosingOrDisposed) return;

        string selected = ofd.FileName;
        string targetPath = string.Equals(Path.GetFileName(selected), "mod.json", StringComparison.OrdinalIgnoreCase)
            ? (Path.GetDirectoryName(selected) ?? selected)
            : selected;

        _isTransferringMod = true;
        _syncPage.SetBusy(true, "正在上传并等待服务器做安全校验和模拟对战检验...", 35);
        try
        {
            string playerName = string.IsNullOrWhiteSpace(_launchPage.PlayerNameInput)
                ? Environment.UserName
                : _launchPage.PlayerNameInput;
            var (ok, msg) = await _communityClient.UploadModAsync(serverBase, targetPath, playerName, _formCts.Token);
            if (IsClosingOrDisposed) return;
            AppendLog($"[社区 Mod] 上传 {Path.GetFileName(targetPath)}：{msg}");
            if (ok)
            {
                MessageBox.Show(this, $"{msg}\n\n现在大家都能在列表里下载，锦标赛房主也可以勾选它开赛。", "上传成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (!IsClosingOrDisposed)
                {
                    await RefreshHubCommunityModsAsync();
                }
            }
            else
            {
                MessageBox.Show(this, msg, "上传未通过", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 上传本地 Mod 异常：{ex.Message}");
                MessageBox.Show(this, $"上传出错：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isTransferringMod = false;
            if (!IsClosingOrDisposed)
            {
                _syncPage.SetBusy(false, "操作已完成。", 100);
            }
        }
    }

    private async Task ApplyPerformanceTuningAsync(PerformanceTuningOptions options)
    {
        if (_isApplyingPerf || IsClosingOrDisposed) return;
        if (_gameInstall == null || !_gameInstall.IsValidGameInstall)
        {
            MessageBox.Show(this, "请先在「快速启动与选服」定位有效的游戏目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _isApplyingPerf = true;
        try
        {
            string gameDir = _gameInstall.GameDirectory;
            PerformanceOperationResult res = await _perfService.ApplyAsync(gameDir, options, AppendLog);
            if (IsClosingOrDisposed) return;
            if (options.OptimizeBootConfig || options.ApplyLauncherPerfSettings)
            {
                PerformanceTunerService.SyncPreloaderIfAvailable(gameDir, AppendLog);
            }
            _preferences.PerformanceOptions = options;
            _perfOptionsEditedInHub = false;
            SavePreferencesQuietly();

            BackupManifest manifest = _perfService.LoadBackupManifest(gameDir);
            _perfPage.UpdateBackupBanner(gameDir, manifest);

            string detail = res.Summary + (res.AppliedItems.Count > 0
                ? "\n\n已生效项：\n• " + string.Join("\n• ", res.AppliedItems)
                : string.Empty);
            MessageBox.Show(this, detail, "性能调优已应用", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 应用性能调优失败：{ex.Message}");
                MessageBox.Show(this, $"应用性能调优失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isApplyingPerf = false;
        }
    }

    private async Task RestorePureOfficialAsync()
    {
        if (_isApplyingPerf || IsClosingOrDisposed) return;
        if (_gameInstall == null || !_gameInstall.IsValidGameInstall)
        {
            MessageBox.Show(this, "请先在「启动与换服」定位有效的游戏目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        DialogResult confirm = MessageBox.Show(
            this,
            "将把所有改动过的游戏配置恢复为原版默认，并关闭自建服插件。\n\n确定立即还原纯净官方原版吗？",
            "确认一键还原纯净官方原版",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (confirm != DialogResult.Yes || IsClosingOrDisposed) return;

        _isApplyingPerf = true;
        try
        {
            string gameDir = _gameInstall.GameDirectory;
            PerformanceOperationResult res = await _perfService.RestorePureOfficialAsync(
                gameDir,
                disableBazaarLauncher: true,
                log: AppendLog);
            if (IsClosingOrDisposed) return;

            PerformanceTuningOptions pureOpt = PerformanceTuningOptions.CreatePureOfficialDefault();
            _perfPage.LoadOptions(pureOpt);
            _preferences.PerformanceOptions = pureOpt;
            _perfOptionsEditedInHub = false;
            _preferences.SelectedMode = ServerMode.PureOfficial;
            SavePreferencesQuietly();

            _launchPage.SelectServerMode(ServerMode.PureOfficial, notify: false);
            _perfPage.UpdateBackupBanner(gameDir, _perfService.LoadBackupManifest(gameDir));
            UpdateGlobalStatusSummary();

            MessageBox.Show(this, res.Summary, "还原完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 还原纯净官方原版失败：{ex.Message}");
                MessageBox.Show(this, $"还原失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isApplyingPerf = false;
        }
    }

    private async Task ExportDiagnosticsZipAsync()
    {
        if (_isExportingDiagnostics || IsClosingOrDisposed) return;
        using var sfd = new SaveFileDialog
        {
            Title = "导出问题日志压缩包 (ZIP)",
            Filter = "ZIP 压缩包 (*.zip)|*.zip",
            FileName = $"BazaarHub_Diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.zip"
        };

        if (sfd.ShowDialog(this) != DialogResult.OK || IsClosingOrDisposed) return;

        _isExportingDiagnostics = true;
        _diagPage.SetExportBusy(true);
        try
        {
            var urls = new List<string>();
            if (_preset.HasPresetRemote)
            {
                urls.Add(_preset.PresetRemoteUrl);
            }
            urls.Add(_standaloneHost.ActiveBaseUrl);
            if (!string.IsNullOrWhiteSpace(_launchPage.CustomServerUrl) &&
                !urls.Any(u => string.Equals(u, _launchPage.CustomServerUrl, StringComparison.OrdinalIgnoreCase)))
            {
                urls.Add(_launchPage.CustomServerUrl);
            }

            string path = await _diagService.ExportZipAsync(
                sfd.FileName,
                _gameInstall?.GameDirectory,
                urls,
                _diagPage.GetAllLogsSnapshot(),
                log: AppendLog,
                cancellationToken: _formCts.Token);
            if (IsClosingOrDisposed) return;

            MessageBox.Show(this, $"问题日志已成功导出至：\n{path}", "导出成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 导出诊断包失败：{ex.Message}");
                MessageBox.Show(this, $"导出诊断包失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isExportingDiagnostics = false;
            if (!IsClosingOrDisposed)
            {
                _diagPage.SetExportBusy(false);
            }
        }
    }

    private async Task CopyCompactDiagnosticsBundleAsync()
    {
        if (_isExportingDiagnostics || IsClosingOrDisposed) return;
        _isExportingDiagnostics = true;
        _diagPage.SetExportBusy(true);
        try
        {
            string activeServer = ResolveActiveServerBase();
            AppendLog("[日志] 正在采集问题日志...");

            string bundle = await _diagService.BuildCompactBundleTextAsync(
                _gameInstall?.GameDirectory,
                activeServer,
                _diagPage.GetAllLogsSnapshot(),
                cancellationToken: _formCts.Token);
            if (IsClosingOrDisposed) return;

            int bytes = System.Text.Encoding.UTF8.GetByteCount(bundle);
            double kb = bytes / 1024.0;
            bool copied = false;
            try
            {
                Clipboard.SetText(bundle);
                copied = true;
            }
            catch
            {
                // 忽略剪贴板被其他进程占用
            }

            string? savedPath = null;
            if (!string.IsNullOrWhiteSpace(_gameInstall?.GameDirectory) && Directory.Exists(_gameInstall.GameDirectory))
            {
                try
                {
                    string cfgDir = Path.Combine(_gameInstall.GameDirectory, "BepInEx", "config");
                    Directory.CreateDirectory(cfgDir);
                    string target = Path.Combine(cfgDir, "bazaar_hub_diag_bundle.txt");
                    File.WriteAllText(target, bundle, new System.Text.UTF8Encoding(false));
                    savedPath = target;
                }
                catch
                {
                    // 落盘失败不影响剪贴板复制
                }
            }

            string summary = copied
                ? $"问题日志已复制到剪贴板（{kb:0.0} KB）。"
                : $"问题日志已保存（{kb:0.0} KB，剪贴板当前被占用，请直接发送保存的文件）。";
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                summary += $"\n保存路径：\n{savedPath}";
            }

            AppendLog($"[成功] 问题日志生成完成（{kb:0.0} KB，剪贴板={(copied ? "已复制" : "未写入")}）。");
            MessageBox.Show(this, summary, "问题日志已就绪", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 生成精简诊断包失败：{ex.Message}");
                MessageBox.Show(this, $"生成精简诊断包失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isExportingDiagnostics = false;
            if (!IsClosingOrDisposed)
            {
                _diagPage.SetExportBusy(false);
            }
        }
    }

    private string? ResolveHubRemoteReportEndpoint()
    {
        string? presetTarget = DiagnosticsExportService.ResolvePresetRemoteReportEndpoint(_preset);
        if (!string.IsNullOrWhiteSpace(presetTarget))
        {
            return presetTarget;
        }
        return HubPresetLoader.ResolveEffectiveRemoteReportUrl(
            _preset,
            ResolveActiveServerBase(),
            _launchPage?.CustomServerUrl);
    }

    private async Task UploadCompactDiagnosticsBundleAsync()
    {
        if (_isExportingDiagnostics || IsClosingOrDisposed) return;
        // 统一优先级链：外置 preset（含 enabled==false 禁用尊重）→ 构建期注入默认云服 → 活跃/自定义远端服
        string? uploadTarget = ResolveHubRemoteReportEndpoint();
        if (string.IsNullOrWhiteSpace(uploadTarget))
        {
            DialogResult fallback = MessageBox.Show(
                this,
                "暂时无法连接反馈服务器，是否改为导出本地日志压缩包（.zip）？",
                "改为本地导出",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);
            if (fallback == DialogResult.Yes && !IsClosingOrDisposed)
            {
                await ExportDiagnosticsZipAsync();
            }
            return;
        }

        // 本地诊断采集仍拉取当前活跃运行中的服务端（单机 127.0.0.1 / 远程 / 第三方自建服）
        string activeServer = ResolveActiveServerBase();
        DialogResult confirm = MessageBox.Show(
            this,
            "即将上传本次问题日志以帮助排查故障（不包含账号密码与个人隐私）。\n\n是否确认上传？",
            "确认上传问题日志",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes || IsClosingOrDisposed) return;

        bool offerZipFallback = false;
        string fallbackReason = string.Empty;
        _isExportingDiagnostics = true;
        _diagPage.SetExportBusy(true);
        try
        {
            AppendLog("[反馈] 正在采集运行日志并上传至反馈服务器...");
            string bundle = await _diagService.BuildCompactBundleTextAsync(
                _gameInstall?.GameDirectory,
                activeServer,
                _diagPage.GetAllLogsSnapshot(),
                cancellationToken: _formCts.Token);
            if (IsClosingOrDisposed) return;

            var (ok, message) = await DiagnosticsExportService.UploadDiagnosticReportAsync(
                uploadTarget,
                bundle,
                _formCts.Token);
            if (IsClosingOrDisposed) return;

            AppendLog(ok ? $"[成功] {message}" : $"[错误] {message}");
            if (ok)
            {
                MessageBox.Show(this, message, "问题日志上传成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                offerZipFallback = true;
                fallbackReason = message;
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 上报诊断包异常：{ex.Message}");
                offerZipFallback = true;
                fallbackReason = $"上报异常：{ex.Message}";
            }
        }
        finally
        {
            _isExportingDiagnostics = false;
            if (!IsClosingOrDisposed)
            {
                _diagPage.SetExportBusy(false);
            }
        }

        if (offerZipFallback && !IsClosingOrDisposed)
        {
            DialogResult exportChoice = MessageBox.Show(
                this,
                $"{fallbackReason}\n\n当前无法连接反馈服务器，是否改为导出本地日志压缩包（.zip）？",
                "上传失败",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (exportChoice == DialogResult.Yes && !IsClosingOrDisposed)
            {
                await ExportDiagnosticsZipAsync();
            }
        }
    }

    private void UpdateGlobalStatusSummary()
    {
        ServerMode mode = _launchPage.SelectedMode;
        string modeName = FormatModeName(mode);

        // 顶部客户端分轨状态胶囊实时联动
        if (_gameInstall?.IsValidGameInstall == true && _gameInstall.HasNonAsciiPath)
        {
            _topPtrPill.SetState(PillTone.Amber, "路径含中文 · 建议迁至英文目录", showDot: false, icon: HubIconKind.Warning);
        }
        else if (_gameInstall?.IsIsolatedStandalone == true)
        {
            _topPtrPill.SetState(PillTone.Green, "独立客户端 · 已隔离 Steam 更新", showDot: false, icon: HubIconKind.Shield);
        }
        else if (_gameInstall?.IsSteamManagedDirectory == true)
        {
            _topPtrPill.SetState(PillTone.Amber, "当前使用 Steam 目录 · 建议一键分轨", showDot: false, icon: HubIconKind.Warning);
        }
        else
        {
            _topPtrPill.SetState(PillTone.Blue, "独立客户端分轨 · 21.x 正式版", showDot: false, icon: HubIconKind.Shield);
        }

        // 侧边栏底部摘要
        _lblSidebarMode.Text = $"模式：{modeName}";
        if (_gameInstall?.IsValidGameInstall == true)
        {
            if (_gameInstall.HasNonAsciiPath)
            {
                _lblSidebarGame.Text = "游戏：路径含中文需迁移";
                _lblSidebarGame.ForeColor = HubTheme.StatusYellow;
                _topGamePill.SetState(PillTone.Amber, "目录含中文需迁移", showDot: true);
            }
            else if (_gameInstall.IsBepInExReady && _gameInstall.IsPluginOutdated)
            {
                string oldVer = string.IsNullOrWhiteSpace(_gameInstall.DisplayPluginVersion)
                    ? "旧版"
                    : $"v{_gameInstall.DisplayPluginVersion}";
                _lblSidebarGame.Text = $"游戏：插件待更新（{oldVer}）";
                _lblSidebarGame.ForeColor = HubTheme.StatusYellow;
                _topGamePill.SetState(PillTone.Amber, $"插件待更新 {oldVer}", showDot: true);
            }
            else if (_gameInstall.IsBepInExReady)
            {
                _lblSidebarGame.Text = "游戏：本体与插件就绪";
                _lblSidebarGame.ForeColor = HubTheme.StatusGreen;
                _topGamePill.SetState(PillTone.Green, "游戏与插件就绪", showDot: true);
            }
            else
            {
                _lblSidebarGame.Text = "游戏：本体就绪（缺插件）";
                _lblSidebarGame.ForeColor = HubTheme.StatusYellow;
                _topGamePill.SetState(PillTone.Amber, "缺少插件", showDot: true);
            }
        }
        else
        {
            _lblSidebarGame.Text = "游戏：未定位目录";
            _lblSidebarGame.ForeColor = HubTheme.StatusYellow;
            _topGamePill.SetState(PillTone.Amber, "未定位游戏目录", showDot: true);
        }

        // 顶部服务端连通状态胶囊 & 诊断页自检卡同步
        PillTone srvTone;
        string srvTitle;
        string srvDetail;

        if (mode == ServerMode.PureOfficial)
        {
            srvTone = PillTone.Blue;
            srvTitle = "纯净官方原版";
            srvDetail = "Enabled = false · 直连官方 Steam";
        }
        else if (_probeResults.TryGetValue(mode, out ServerProbeResult? probe))
        {
            if (probe.IsOnline)
            {
                srvTone = probe.LatencyMs <= 120 ? PillTone.Green : (probe.LatencyMs <= 300 ? PillTone.Amber : PillTone.Red);
                srvTitle = $"{FormatShortModeName(mode)} {probe.LatencyMs}ms";
                srvDetail = probe.StatusMessage;
            }
            else if (mode == ServerMode.LocalStandalone)
            {
                srvTone = _standaloneHost.IsManagedServerRunning ? PillTone.Green : PillTone.Amber;
                srvTitle = _standaloneHost.IsManagedServerRunning ? "单机服运行中" : "单机服待拉起";
                srvDetail = _standaloneHost.IsManagedServerRunning
                    ? (_standaloneHost.IsPortFallbackActive
                        ? $"已自动避让 8080 占用 → 127.0.0.1:{_standaloneHost.ActivePort}"
                        : $"127.0.0.1:{_standaloneHost.ActivePort} 托管就绪")
                    : "点击启动时自动拉起本地服";
            }
            else
            {
                srvTone = PillTone.Red;
                srvTitle = $"{FormatShortModeName(mode)} 离线";
                srvDetail = probe.StatusMessage;
            }
        }
        else
        {
            srvTone = PillTone.Neutral;
            srvTitle = $"{FormatShortModeName(mode)} 探测中";
            srvDetail = "正在检测服务器连通状态...";
        }

        _topServerPill.SetState(srvTone, srvTitle, showDot: true);
        string? standaloneDetail = _standaloneHost.IsManagedServerRunning
            ? (_standaloneHost.IsPortFallbackActive
                ? $"已避让 8080 → 127.0.0.1:{_standaloneHost.ActivePort} · {_standaloneHost.ActiveStateDirectory}"
                : $"127.0.0.1:{_standaloneHost.ActivePort} · {_standaloneHost.ActiveStateDirectory}")
            : _standaloneHost.ActiveStateDirectory;
        _diagPage.UpdateHealthCards(
            _gameInstall,
            srvTitle,
            srvDetail,
            srvTone,
            _standaloneHost.IsManagedServerRunning,
            standaloneDetail);
        _workshopPlannerPage.UpdateTargetServerDisplay(modeName, ResolveActiveServerBase(mode));
    }

    private void SavePreferencesQuietly()
    {
        try
        {
            _configService.SaveHubPreferences(_preferences);
        }
        catch
        {
            // 忽略非关键偏好保存失败
        }
    }

    private void AppendLog(string message)
    {
        if (IsClosingOrDisposed) return;
        _diagPage.AppendLog(message);
    }

    private string FormatModeName(ServerMode mode) => mode switch
    {
        ServerMode.PresetRemote => _preset.HasPresetRemote ? _preset.PresetRemoteName : "本地单机离线版",
        ServerMode.LocalStandalone => "本地单机离线版",
        ServerMode.CustomServer => "自定义服务器",
        ServerMode.PureOfficial => "纯净官方原版",
        _ => "未知模式"
    };

    private string FormatShortModeName(ServerMode mode) => mode switch
    {
        ServerMode.PresetRemote => _preset.HasPresetRemote ? _preset.PresetRemoteShortName : "本地单机",
        ServerMode.LocalStandalone => "本地单机",
        ServerMode.CustomServer => "自定义服",
        ServerMode.PureOfficial => "官方原版",
        _ => "节点"
    };

    private static Label CreateNavGroupLabel(string text) => new()
    {
        Text = text,
        Font = HubTheme.FontCaption,
        ForeColor = HubTheme.TextMuted,
        AutoSize = true,
        Dock = DockStyle.Top,
        Padding = new Padding(22, 4, 0, 6),
        Margin = new Padding(0)
    };

    private void RefreshSaveDirectoryDisplay()
    {
        if (IsClosingOrDisposed) return;
        try
        {
            string stateDir = _standaloneHost.ResolvePreferredStateDirectoryForUi();
            bool hasDb = File.Exists(Path.Combine(stateDir, "bazaar.db"));
            _launchPage.SetSaveDirectoryPath(stateDir, hasDb);
            _diagPage.SetSaveStateDirectory(stateDir, hasDb);
        }
        catch { }
    }

    private void OpenSaveStateDirectory()
    {
        try
        {
            (string? serverDir, string? dataDir) = _standaloneHost.TryResolveBundledServerAndDataDirs();
            string stateDir = StandaloneServerHost.ResolveAndMigrateStateDirectory(serverDir, dataDir, AppendLog);
            Directory.CreateDirectory(stateDir);
            RefreshSaveDirectoryDisplay();
            OpenDirectorySafely(stateDir);
            AppendLog($"[存档] 已打开独立用户存档目录：{stateDir}");
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 打开存档目录失败：{ex.Message}");
            MessageBox.Show(this, $"无法打开存档目录：\n{ex.Message}", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ShowPcUpdateAndSaveGuideDialog()
    {
        string stateDir = _standaloneHost.ResolvePreferredStateDirectoryForUi();
        MessageBox.Show(
            this,
            "PC 版更新与存档说明：\n\n" +
            "1. 如何更新到新版本\n" +
            "   从 QQ 群 / 夸克网盘 / GitHub 下载新版压缩包，解压到一个新文件夹即可，旧文件夹可直接删除。\n\n" +
            "2. 存档会不会丢？\n" +
            $"   单机存档独立存放在：\n   {stateDir}\n" +
            "   与程序目录分开保存，删除旧版文件夹不会影响你的存档。\n\n" +
            "3. 换电脑 / 跨设备同步\n" +
            "   点击「导出存档」可生成 .bazaarsave.zip 文件，在另一台电脑或安卓端导入即可同步进度；\n" +
            "   点击「清理更新残留」可清理临时备份文件，不影响存档与 Mod。",
            "更新与存档说明",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void RunCleanUpdateResiduals()
    {
        if (IsClosingOrDisposed || _isBusySaveOperation) return;
        try
        {
            (string? serverDir, string? dataDir) = _standaloneHost.TryResolveBundledServerAndDataDirs();
            CleanupReport report = UpdateArtifactHygieneService.CleanUpdateResiduals(
                gameDir: _gameInstall?.IsValidGameInstall == true ? _gameInstall.GameDirectory : null,
                serverDir: serverDir,
                dataDir: dataDir,
                includeStaleStaging: !_isSyncing && !_isLaunching,
                log: AppendLog);

            MessageBox.Show(
                this,
                report.SummaryMessage,
                "更新残留清理完成",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[错误] 清理更新残留失败：{ex.Message}");
            MessageBox.Show(this, $"清理过程中出现异常：\n{ex.Message}", "清理失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task<SaveBackupOperationResult> ExportCurrentSaveToFileAsync(string targetPath, CancellationToken cancellationToken)
    {
        string playerName = _launchPage.PlayerNameInput;
        ServerMode mode = _launchPage.SelectedMode;

        if (mode is ServerMode.PresetRemote or ServerMode.CustomServer)
        {
            string serverBase = ResolveActiveServerBase(mode);
            AppendLog($"[存档导出] 正在从已连接服务端导出跨端通用存档：{serverBase}...");
            return await SaveBackupService.ExportFromServerAsync(
                _saveBackupHttp, serverBase, playerName, targetPath, cancellationToken);
        }

        if (_standaloneHost.IsManagedServerRunning)
        {
            string localBase = _standaloneHost.ActiveBaseUrl;
            AppendLog($"[存档导出] 本地单机服运行中，正在通过服务端接口导出纯 JSON 跨端存档：{localBase}...");
            return await SaveBackupService.ExportFromServerAsync(
                _saveBackupHttp, localBase, playerName, targetPath, cancellationToken);
        }

        (string? serverDir, string? dataDir) = _standaloneHost.TryResolveBundledServerAndDataDirs();
        string stateDir = StandaloneServerHost.ResolveAndMigrateStateDirectory(serverDir, dataDir, AppendLog);
        RefreshSaveDirectoryDisplay();
        AppendLog($"[存档导出] 正在离线打包独立单机存档目录：{stateDir}...");
        return SaveBackupService.ExportOfflineStandaloneBackup(
            stateDir, targetPath, _preferences, playerName, LauncherConstants.HubVersion);
    }

    private async Task ExportSaveBackupAsync()
    {
        if (IsClosingOrDisposed || _isBusySaveOperation) return;
        _isBusySaveOperation = true;
        _launchPage.SetSaveBackupBusy(true);
        _diagPage.SetSaveBackupBusy(true);
        try
        {
            string playerName = _launchPage.PlayerNameInput;
            using var dlg = new SaveFileDialog
            {
                Title = "导出大盗扎跨端存档备份（PC ↔ 手机互通）",
                Filter = "大盗扎存档备份 (*.bazaarsave.zip)|*.bazaarsave.zip",
                DefaultExt = "bazaarsave.zip",
                AddExtension = true,
                FileName = SaveBackupService.BuildDefaultBackupFileName(playerName)
            };

            if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.FileName))
            {
                return;
            }

            string targetPath = dlg.FileName;
            if (!targetPath.EndsWith(SaveBackupService.BackupFileExtension, StringComparison.OrdinalIgnoreCase))
            {
                targetPath += SaveBackupService.BackupFileExtension;
            }

            SaveBackupOperationResult result = await ExportCurrentSaveToFileAsync(targetPath, _formCts.Token);

            if (IsClosingOrDisposed) return;

            if (result.Success)
            {
                AppendLog($"[存档导出] 成功：{result.OutputPath}");
                DialogResult openFolder = MessageBox.Show(
                    this,
                    $"{result.Message}\n\n保存位置：\n{result.OutputPath}\n\n（可直接发送到手机或其他电脑导入，或使用「口令传存档」一键直传。）\n\n是否立即打开所在文件夹？",
                    "存档导出成功",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information);
                if (openFolder == DialogResult.Yes)
                {
                    OpenDirectorySafely(Path.GetDirectoryName(result.OutputPath));
                }
            }
            else
            {
                AppendLog($"[存档导出] 失败：{result.Message}");
                MessageBox.Show(this, result.Message, "导出存档失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 导出存档异常：{ex.Message}");
                MessageBox.Show(this, $"导出存档失败：\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isBusySaveOperation = false;
            if (!IsClosingOrDisposed)
            {
                _launchPage.SetSaveBackupBusy(false);
                _diagPage.SetSaveBackupBusy(false);
            }
        }
    }

    private async Task<SaveBackupOperationResult?> ImportValidatedSaveZipAsync(
        string zipPath,
        SaveBackupInspectionResult inspect,
        CancellationToken cancellationToken)
    {
        string playerName = _launchPage.PlayerNameInput;
        ServerMode mode = _launchPage.SelectedMode;

        if (mode is ServerMode.PresetRemote or ServerMode.CustomServer)
        {
            string serverBase = ResolveActiveServerBase(mode);
            AppendLog($"[存档导入] 正在向服务端提交导入：{serverBase}...");
            return await SaveBackupService.ImportToServerAsync(
                _saveBackupHttp, serverBase, playerName, zipPath, cancellationToken: cancellationToken);
        }

        (string? serverDir, string? dataDir) = _standaloneHost.TryResolveBundledServerAndDataDirs();
        string stateDir = StandaloneServerHost.ResolveAndMigrateStateDirectory(serverDir, dataDir, AppendLog);

        // 若单机服已在运行，或者导入包是跨端纯 JSON（如从手机端导出），走本地服务端接口安全事务写入
        if (_standaloneHost.IsManagedServerRunning || inspect.HasPortableAccountJson)
        {
            if (!_standaloneHost.IsManagedServerRunning)
            {
                AppendLog("[存档导入] 检测到跨端通用存档包，正在自动拉起本地单机服完成安全导入...");
                (bool ready, string startMsg) = await _standaloneHost.EnsureStartedAsync(
                    StandaloneServerHost.DefaultStandalonePort,
                    AppendLog,
                    cancellationToken,
                    _gameInstall?.GameDirectory);
                if (IsClosingOrDisposed) return null;
                RefreshStandaloneStatusUi();
                if (!ready)
                {
                    return new SaveBackupOperationResult
                    {
                        Success = false,
                        Message = $"无法启动本地单机服以导入跨端存档：\n{startMsg}"
                    };
                }
            }

            return await SaveBackupService.ImportToServerAsync(
                _saveBackupHttp,
                _standaloneHost.ActiveBaseUrl,
                playerName,
                zipPath,
                localStateDirForExtraSnapshot: stateDir,
                cancellationToken: cancellationToken);
        }

        AppendLog($"[存档导入] 正在离线原子恢复本地单机存档至：{stateDir}...");
        SaveBackupOperationResult offlineResult = SaveBackupService.ImportOfflineStandaloneBackup(zipPath, stateDir, log: AppendLog);
        if (offlineResult.Success &&
            !string.IsNullOrWhiteSpace(inspect.PlayerName) &&
            !string.Equals(inspect.PlayerName.Trim(), playerName.Trim(), StringComparison.Ordinal))
        {
            string importedNick = inspect.PlayerName.Trim();
            _launchPage.SetPlayerNameInput(importedNick);
            if (_gameInstall?.IsValidGameInstall == true)
            {
                SaveClientConfigFromUi(showFeedback: false);
            }
            offlineResult.Warnings.Add($"已自动将玩家账号昵称同步为原存档昵称「{importedNick}」，启动游戏即可保留原排位与进度。");
            AppendLog($"[存档导入] 已同步玩家账号昵称为原存档昵称：{importedNick}");
        }
        return offlineResult;
    }

    private async Task ImportSaveBackupAsync()
    {
        if (IsClosingOrDisposed || _isBusySaveOperation) return;

        if (UpdateSyncService.IsGameProcessRunning())
        {
            MessageBox.Show(
                this,
                "检测到《The Bazaar》游戏正在运行。\n\n为防止存档冲突，请先完全关闭游戏后再导入存档。",
                "请先关闭游戏",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        _isBusySaveOperation = true;
        _launchPage.SetSaveBackupBusy(true);
        _diagPage.SetSaveBackupBusy(true);
        try
        {
            using var dlg = new OpenFileDialog
            {
                Title = "选择要导入的大盗扎存档备份（.bazaarsave.zip）",
                Filter = "大盗扎存档备份 (*.bazaarsave.zip)|*.bazaarsave.zip|ZIP 文件 (*.zip)|*.zip",
                CheckFileExists = true
            };

            if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.FileName))
            {
                return;
            }

            string zipPath = dlg.FileName;
            SaveBackupInspectionResult inspect = SaveBackupService.InspectAndValidateBackupZip(zipPath);
            if (!inspect.IsValid)
            {
                AppendLog($"[存档导入] 安全校验拦截：{inspect.ErrorMessage}");
                MessageBox.Show(this, $"无法导入该文件：\n{inspect.ErrorMessage}", "备份文件校验失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string kindText = inspect.HasPortableAccountJson && inspect.HasStandaloneDb
                ? "跨端存档 + 单机库"
                : (inspect.HasPortableAccountJson ? "跨端通用存档（PC / 手机通用）" : "PC 单机存档");
            string playerDisplay = string.IsNullOrWhiteSpace(inspect.PlayerName) ? "未记录" : inspect.PlayerName;
            string timeDisplay = string.IsNullOrWhiteSpace(inspect.ExportedAtUtc) ? "未知" : inspect.ExportedAtUtc;

            DialogResult confirm = MessageBox.Show(
                this,
                $"已通过安全与完整性校验：\n" +
                $"· 文件名：{Path.GetFileName(zipPath)}\n" +
                $"· 备份类型：{kindText}\n" +
                $"· 导出昵称：{playerDisplay}\n" +
                $"· 导出时间：{timeDisplay}\n\n" +
                "导入前系统将自动为您当前的现有存档留存一份本地安全快照（防止误操作）。\n\n确认立即导入该存档吗？",
                "确认导入存档备份",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (confirm != DialogResult.Yes || IsClosingOrDisposed)
            {
                return;
            }

            SaveBackupOperationResult? result = await ImportValidatedSaveZipAsync(zipPath, inspect, _formCts.Token);
            if (result == null || IsClosingOrDisposed) return;
            RefreshSaveDirectoryDisplay();

            if (result.Success)
            {
                AppendLog($"[存档导入] 完成：{result.Message}");
                string warnBlock = result.Warnings.Count > 0
                    ? "\n\n注意事项：\n- " + string.Join("\n- ", result.Warnings)
                    : string.Empty;
                MessageBox.Show(
                    this,
                    result.Message + warnBlock,
                    "存档导入成功",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            else
            {
                AppendLog($"[存档导入] 失败：{result.Message}");
                MessageBox.Show(this, result.Message, "存档导入失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 导入存档异常：{ex.Message}");
                MessageBox.Show(this, $"导入存档失败：\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            _isBusySaveOperation = false;
            if (!IsClosingOrDisposed)
            {
                _launchPage.SetSaveBackupBusy(false);
                _diagPage.SetSaveBackupBusy(false);
            }
        }
    }

    private string? ResolveOssApiServerBase()
    {
        ServerMode mode = _launchPage.SelectedMode;
        if (mode is ServerMode.PresetRemote or ServerMode.CustomServer)
        {
            string active = ResolveActiveServerBase(mode);
            if (!string.IsNullOrWhiteSpace(active))
            {
                return active;
            }
        }

        string? remoteEndpoint = ResolveHubRemoteReportEndpoint();
        if (!string.IsNullOrWhiteSpace(remoteEndpoint))
        {
            return remoteEndpoint;
        }

        if (_standaloneHost.IsManagedServerRunning)
        {
            return _standaloneHost.ActiveBaseUrl;
        }

        return null;
    }

    private async Task CheckAndApplyOnlineUpdateAsync()
    {
        if (IsClosingOrDisposed || _isCheckingOnlineUpdate || _isLaunching) return;

        _isCheckingOnlineUpdate = true;
        _launchPage.SetOnlineUpdateBusy(true, "正在检查新版本...", 15);
        try
        {
            string? serverBase = ResolveOssApiServerBase();
            string? gameDir = _gameInstall?.IsValidGameInstall == true ? _gameInstall.GameDirectory : null;
            (string hubExeDir, string packageRootDir) = OssOnlineUpdateService.ResolveHubLayoutDirectories(AppContext.BaseDirectory);

            AppendLog("[在线更新] 开始检查在线更新...");
            if (!string.Equals(hubExeDir, packageRootDir, StringComparison.OrdinalIgnoreCase))
            {
                AppendLog($"[在线更新] 已识别整包目录结构：启动器={hubExeDir}，包根目录={packageRootDir}");
            }
            OssUpdateCheckResult check = await _ossUpdateService.CheckForUpdatesAsync(
                serverBase,
                gameDir,
                hubExeDir,
                _preset,
                _formCts.Token);
            if (IsClosingOrDisposed) return;

            if (!check.IsConfigured)
            {
                _launchPage.SetOnlineUpdateBusy(false, check.Message, 0);
                AppendLog($"[在线更新] {check.Message}");
                MessageBox.Show(this, check.Message, "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (!check.Success)
            {
                _launchPage.SetOnlineUpdateBusy(false, check.Message, 0);
                AppendLog($"[在线更新] 检查失败：{check.Message}");
                MessageBox.Show(this, check.Message, "检查更新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!check.HasUpdate)
            {
                _launchPage.SetOnlineUpdateBusy(false, check.Message, 100);
                AppendLog($"[在线更新] {check.Message}");
                MessageBox.Show(this, check.Message, "已是最新版本", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _launchPage.SetOnlineUpdateBusy(false, check.Message, 100);
            AppendLog($"[在线更新] {check.Message}");

            bool needsGameDir = check.ChangedFiles.Any(f => string.Equals(f.TargetScope, "game", StringComparison.OrdinalIgnoreCase));
            using var confirmDlg = new OnlineUpdateConfirmDialog(check, hasGameDir: !string.IsNullOrWhiteSpace(gameDir), needsGameDir: needsGameDir);
            if (confirmDlg.ShowDialog(this) != DialogResult.OK || IsClosingOrDisposed)
            {
                return;
            }

            if (needsGameDir && string.IsNullOrWhiteSpace(gameDir))
            {
                MessageBox.Show(
                    this,
                    "本次更新需要更新游戏目录内的文件，请先在首页定位有效的《The Bazaar》游戏安装目录后再更新。",
                    "请先定位游戏目录",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            if (needsGameDir && UpdateSyncService.IsGameProcessRunning())
            {
                MessageBox.Show(
                    this,
                    "检测到《The Bazaar》游戏正在运行，请先完全关闭游戏窗口后再进行更新。",
                    "请先关闭游戏",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            _launchPage.SetOnlineUpdateBusy(true, "正在准备下载更新...", 5);
            var progress = new Progress<OssDeltaApplyProgress>(p =>
            {
                if (!IsClosingOrDisposed)
                {
                    _launchPage.SetOnlineUpdateBusy(true, p.Message, p.Percent);
                }
            });

            bool updatesBundledServer = check.ChangedFiles.Any(f =>
            {
                if (!string.Equals(f.TargetScope, "hub", StringComparison.OrdinalIgnoreCase))
                    return false;
                string rel = (f.RelativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
                return rel.StartsWith("server/", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith("data/", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith("ghost_pool_balanced", StringComparison.OrdinalIgnoreCase);
            });
            bool stoppedStandaloneForUpdate = false;

            OssDeltaApplyResult apply = await _ossUpdateService.ApplyDeltaUpdateAsync(
                check,
                gameDir,
                hubExeDir,
                progress,
                AppendLog,
                _formCts.Token,
                beforeCommitHubFilesAsync: async ct =>
                {
                    if (!updatesBundledServer || !_standaloneHost.IsManagedServerRunning)
                    {
                        return;
                    }

                    AppendLog("[在线更新] 本次更新包含本地单机服文件，正在先停止单机服以释放文件占用...");
                    await Task.Run(() => _standaloneHost.StopManagedServer(AppendLog), ct);
                    await Task.Delay(350, ct);
                    stoppedStandaloneForUpdate = true;
                    if (!IsClosingOrDisposed && IsHandleCreated)
                    {
                        try { BeginInvoke(RefreshStandaloneStatusUi); } catch { }
                    }
                });
            if (IsClosingOrDisposed) return;

            if (!apply.Success)
            {
                if (stoppedStandaloneForUpdate)
                {
                    RefreshStandaloneStatusUi();
                }
                _launchPage.SetOnlineUpdateBusy(false, apply.Message, 0);
                MessageBox.Show(
                    this,
                    apply.Message,
                    apply.BlockedByRunningGame ? "请先关闭游戏" : "更新未完成",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            if (stoppedStandaloneForUpdate)
            {
                RefreshStandaloneStatusUi();
            }
            RefreshGameInstallSnapshotQuietly();
            _launchPage.SetOnlineUpdateBusy(false, apply.Message, 100);

            if (apply.RequiresHubRestart && !string.IsNullOrWhiteSpace(apply.HubSwapScriptPath))
            {
                MessageBox.Show(
                    this,
                    $"{apply.Message}\n\n点击确定后将自动重启启动器并完成新版替换。",
                    "即将重启完成更新",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);

                if (_standaloneHost.IsManagedServerRunning)
                {
                    _standaloneHost.StopManagedServer(AppendLog);
                }

                if (OssOnlineUpdateService.LaunchHubSwapScript(apply.HubSwapScriptPath))
                {
                    _skipCloseConfirmForRestart = true;
                    Close();
                }
                else
                {
                    MessageBox.Show(
                        this,
                        $"自动重启脚本未能启动，请关闭启动器后手动运行以下目录中的新版文件：\n{apply.HubStagedExePath}",
                        "请手动重启完成更新",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return;
            }

            string standaloneRestartHint = stoppedStandaloneForUpdate
                ? "\n\n本地单机服已为本次更新自动停止，下次点击启动游戏时会自动拉起新版单机服。"
                : string.Empty;
            MessageBox.Show(
                this,
                $"{apply.Message}{standaloneRestartHint}\n\n现在可以直接启动游戏体验新版本了。",
                "更新完成",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[在线更新] 异常：{ex.Message}");
                _launchPage.SetOnlineUpdateBusy(false, $"检查更新失败：{ex.Message}", 0);
                MessageBox.Show(this, $"检查更新时出现异常：\n{ex.Message}", "更新出错", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _isCheckingOnlineUpdate = false;
            if (!IsClosingOrDisposed)
            {
                _launchPage.SetOnlineUpdateBusy(false);
            }
        }
    }

    private string? ResolveCloudSaveServerBase()
    {
        string? existing = _cloudSaveService.TryLoadSession()?.CloudServerBase;
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }

        ServerMode mode = _launchPage.SelectedMode;
        if (mode is ServerMode.PresetRemote or ServerMode.CustomServer)
        {
            string active = ResolveActiveServerBase(mode);
            if (!string.IsNullOrWhiteSpace(active))
            {
                return active;
            }
        }

        if (_preset.HasPresetRemote && !string.IsNullOrWhiteSpace(_preset.PresetRemoteUrl))
        {
            return _preset.PresetRemoteUrl;
        }

        string? remoteEndpoint = ResolveHubRemoteReportEndpoint();
        if (!string.IsNullOrWhiteSpace(remoteEndpoint))
        {
            return remoteEndpoint;
        }

        if (_standaloneHost.IsManagedServerRunning)
        {
            return _standaloneHost.ActiveBaseUrl;
        }

        return null;
    }

    private async Task ProbeCloudSaveNewerSilentlyAsync()
    {
        if (IsClosingOrDisposed) return;
        try
        {
            CloudSaveNewerCheckResult probe = await _cloudSaveService.CheckHasNewerCloudSaveAsync(_formCts.Token);
            if (IsClosingOrDisposed) return;
            _launchPage.SetCloudSaveHasNewerBadge(probe.HasNewerFromOtherDevice, probe.TooltipText);
            if (probe.HasNewerFromOtherDevice && probe.Latest != null)
            {
                AppendLog($"[云存档] 检测到另一台设备（{probe.Latest.FormatDeviceDisplay()}）上传了新存档。");
            }
        }
        catch
        {
            // 后台静默探测失败不弹框、不影响正常使用
        }
    }

    private void HandleAutoSyncCloudSaveToggled(bool enabled)
    {
        if (IsClosingOrDisposed) return;

        if (enabled && _cloudSaveService.TryLoadSession() == null)
        {
            _launchPage.SetAutoSyncCloudSaveChecked(false);
            _preferences.AutoSyncCloudSave = false;
            SavePreferencesQuietly();

            DialogResult goLogin = MessageBox.Show(
                this,
                "开启「自动同步云存档」前，请先登录你的云存档账号。\n\n是否现在打开云存档窗口登录？",
                "请先登录云存档",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);
            if (goLogin == DialogResult.Yes && !IsClosingOrDisposed)
            {
                OpenCloudSaveDialog();
            }
            return;
        }

        SetAutoSyncCloudSavePreference(enabled);
    }

    private void SetAutoSyncCloudSavePreference(bool enabled)
    {
        _preferences.AutoSyncCloudSave = enabled;
        _launchPage.SetAutoSyncCloudSaveChecked(enabled);
        SavePreferencesQuietly();
        AppendLog(enabled
            ? "[云存档] 已开启「自动同步云存档」（开局前自动检查云端新档，退出后自动上传本机进度，冲突时先询问）。"
            : "[云存档] 已关闭「自动同步云存档」。");
    }

    private async Task<LocalSaveMetadataSnapshot> ProbeLocalSaveMetadataAsync(
        ServerMode mode,
        string? activeServerBase,
        CancellationToken ct)
    {
        string playerName = _launchPage.PlayerNameInput;
        (string? serverDir, string? dataDir) = _standaloneHost.TryResolveBundledServerAndDataDirs();
        string stateDir = StandaloneServerHost.ResolveAndMigrateStateDirectory(serverDir, dataDir, log: null);
        (bool hasLocalDb, DateTimeOffset? dbModifiedUtc) = CloudSaveSyncService.ProbeLocalStateDirectory(stateDir);

        CloudSaveSummary? summary = null;
        if (!string.IsNullOrWhiteSpace(activeServerBase) &&
            (mode is ServerMode.PresetRemote or ServerMode.CustomServer || _standaloneHost.IsManagedServerRunning))
        {
            summary = await CloudSaveSyncService.TryFetchLocalSaveSummaryFromServerAsync(
                _saveBackupHttp,
                activeServerBase,
                playerName,
                ct);
        }

        bool hasLocalSave = hasLocalDb || (summary != null && summary.HasAnyProgress);
        return new LocalSaveMetadataSnapshot
        {
            HasLocalSave = hasLocalSave,
            LocalModifiedAtUtc = dbModifiedUtc,
            Summary = summary ?? new CloudSaveSummary()
        };
    }

    private async Task<bool> TryAutoPullCloudSaveBeforeLaunchAsync(
        ServerMode mode,
        string activeServerBase,
        CancellationToken ct)
    {
        CloudSaveSession? session = _cloudSaveService.TryLoadSession();
        if (session == null || !_preferences.AutoSyncCloudSave)
        {
            return true;
        }

        _launchPage.SetLaunchBusy(true, "正在检查云端最新存档...", 88);
        try
        {
            using var statusCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            statusCts.CancelAfter(TimeSpan.FromSeconds(8));

            CloudSaveStatusResult status = await _cloudSaveService.GetStatusAsync(statusCts.Token);
            if (IsClosingOrDisposed) return false;

            if (status.AuthExpired)
            {
                AppendLog("[云存档] 自动同步提示：云存档登录已过期，本次跳过自动同步，可直接进入游戏。");
                return true;
            }
            if (!status.Ok)
            {
                AppendLog($"[云存档] 启动前检查云端存档未连通，已跳过自动同步继续启动：{status.Message}");
                return true;
            }

            LocalSaveMetadataSnapshot localMeta = await ProbeLocalSaveMetadataAsync(mode, activeServerBase, statusCts.Token);
            if (IsClosingOrDisposed) return false;

            AutoSyncDecision<AutoSyncPullAction> decision = CloudSaveAutoSyncPolicy.EvaluatePreLaunchPull(
                autoSyncEnabled: true,
                session: session,
                cloudLatest: status.Latest,
                local: localMeta);

            AppendLog($"[云存档] 开局前自动同步判定：{decision.Action}（{decision.ReasonCode}）");

            if (decision.Action is AutoSyncPullAction.SkipDisabled or AutoSyncPullAction.SkipNoCloudSave or AutoSyncPullAction.SkipUpToDate)
            {
                return true;
            }

            bool shouldDownload;
            if (decision.Action == AutoSyncPullAction.AutoDownload)
            {
                shouldDownload = true;
            }
            else
            {
                int choice = ShowAutoSyncPreLaunchConflictDialog(status.Latest!, localMeta, decision.FriendlyMessage);
                if (choice == 2) return false; // 取消启动
                shouldDownload = choice == 0;  // 0=下载云端覆盖本机，1=保留本机继续
            }

            if (!shouldDownload)
            {
                AppendLog("[云存档] 玩家选择保留本机存档继续启动游戏。");
                return true;
            }

            _launchPage.SetLaunchBusy(true, "正在备份本机并同步云端最新存档...", 90);
            (string? serverDir, string? dataDir) = _standaloneHost.TryResolveBundledServerAndDataDirs();
            string stateDir = StandaloneServerHost.ResolveAndMigrateStateDirectory(serverDir, dataDir, log: null);
            string prePullSnap = SaveBackupService.TryCreateAutoLocalSnapshot(stateDir, _launchPage.PlayerNameInput, "auto_before_pull");
            if (!string.IsNullOrEmpty(prePullSnap))
            {
                AppendLog($"[云存档] 已自动留存本机同步前备份：{Path.GetFileName(prePullSnap)}");
            }

            string tempZipPath = Path.Combine(Path.GetTempPath(), $"bazaar_autosync_pull_{Guid.NewGuid():N}{SaveBackupService.BackupFileExtension}");
            try
            {
                CloudSaveDownloadResult dlRes = await _cloudSaveService.DownloadCloudSaveAsync("latest", tempZipPath, ct);
                if (!dlRes.Ok)
                {
                    AppendLog($"[云存档] 开局前自动拉取失败：{dlRes.Message}");
                    DialogResult cont = MessageBox.Show(
                        this,
                        $"自动同步云端存档未成功：{dlRes.Message}\n\n是否使用当前本机存档继续启动游戏？",
                        "云存档自动同步提示",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    return cont == DialogResult.Yes;
                }

                SaveBackupInspectionResult inspect = SaveBackupService.InspectAndValidateBackupZip(tempZipPath);
                if (!inspect.IsValid)
                {
                    AppendLog($"[云存档] 下载的云端存档校验未通过：{inspect.ErrorMessage}");
                    DialogResult cont = MessageBox.Show(
                        this,
                        "下载的云端存档核对未通过，本机存档未受影响。\n\n是否使用当前本机存档继续启动游戏？",
                        "云存档自动同步提示",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    return cont == DialogResult.Yes;
                }

                SaveBackupOperationResult? importRes = await ImportValidatedSaveZipAsync(tempZipPath, inspect, ct);
                if (importRes == null || !importRes.Success)
                {
                    string failMsg = importRes?.Message ?? "恢复云端存档未完成。";
                    AppendLog($"[云存档] 开局前恢复失败：{failMsg}");
                    DialogResult cont = MessageBox.Show(
                        this,
                        $"同步云端存档到本机失败：{failMsg}\n\n原有本机存档未受影响，是否继续启动游戏？",
                        "云存档自动同步提示",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    return cont == DialogResult.Yes;
                }

                CloudSaveSummary syncedSummary = status.Latest?.Summary.HasKnownStats == true
                    ? status.Latest.Summary
                    : CloudSaveSyncService.ExtractSummaryFromBackupZip(tempZipPath);
                if (status.Latest != null && status.Latest.Revision > 0)
                {
                    _cloudSaveService.UpdateLastSyncedBaseline(status.Latest.Revision, syncedSummary, DateTimeOffset.UtcNow);
                }
                _launchPage.SetCloudSaveHasNewerBadge(false, null);
                RefreshSaveDirectoryDisplay();
                AppendLog($"[云存档] 开局前已自动同步云端最新存档（版本 #{status.Latest?.Revision ?? 0}）。");
                return true;
            }
            finally
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            }
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppendLog($"[云存档] 开局前自动同步异常，已跳过继续启动：{ex.Message}");
            return true;
        }
    }

    /// <summary>返回 0=使用云端存档，1=保留本机继续，2=取消启动。</summary>
    private int ShowAutoSyncPreLaunchConflictDialog(
        CloudSaveSlotInfo cloudLatest,
        LocalSaveMetadataSnapshot localMeta,
        string reason)
    {
        string localTime = localMeta.LocalModifiedAtUtc.HasValue
            ? localMeta.LocalModifiedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : "未知时间";
        string localProgress = localMeta.Summary.HasKnownStats
            ? localMeta.Summary.FormatDisplayLine()
            : (localMeta.HasLocalSave ? "本机已有存档记录" : "本机暂无存档");

        var btnUseCloud = new TaskDialogButton("使用云端存档（自动备份本机）");
        var btnKeepLocal = new TaskDialogButton("保留本机存档继续启动");
        var btnCancel = new TaskDialogButton("取消启动");

        var page = new TaskDialogPage
        {
            Caption = "云存档同步确认",
            Heading = "本机和云端存档存在差异，请选择保留哪一份",
            Text =
                $"{reason}\n\n" +
                $"• 云端存档：{cloudLatest.FormatLocalTime()} · {cloudLatest.FormatDeviceDisplay()}\n" +
                $"  进度：{cloudLatest.Summary.FormatDisplayLine()}\n" +
                $"• 本机存档：{localTime}\n" +
                $"  进度：{localProgress}",
            Icon = TaskDialogIcon.Warning,
            DefaultButton = btnKeepLocal,
            AllowCancel = true,
            Buttons = { btnUseCloud, btnKeepLocal, btnCancel }
        };

        TaskDialogButton clicked = TaskDialog.ShowDialog(this, page);
        if (clicked == btnUseCloud) return 0;
        if (clicked == btnKeepLocal) return 1;
        return 2;
    }

    private async Task HandleAutoUploadCloudSaveAfterGameExitAsync(
        ServerMode mode,
        string activeServerBase,
        int exitCode)
    {
        if (IsClosingOrDisposed || !_preferences.AutoSyncCloudSave || _isBusySaveOperation)
        {
            return;
        }

        CloudSaveSession? session = _cloudSaveService.TryLoadSession();
        if (session == null)
        {
            return;
        }

        _isBusySaveOperation = true;
        try
        {
            // 等待服务端落盘收尾
            await Task.Delay(500, _formCts.Token);
            if (IsClosingOrDisposed) return;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_formCts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));

            CloudSaveStatusResult status = await _cloudSaveService.GetStatusAsync(timeoutCts.Token);
            if (IsClosingOrDisposed) return;
            if (!status.Ok)
            {
                AppendLog($"[云存档] 游戏退出后检查云端状态失败，本次未自动上传：{status.Message}");
                return;
            }

            string playerName = string.Empty;
            if (IsHandleCreated && !IsClosingOrDisposed)
            {
                try { playerName = (string)Invoke(() => _launchPage.PlayerNameInput); } catch { }
            }

            (string? serverDir, string? dataDir) = _standaloneHost.TryResolveBundledServerAndDataDirs();
            string stateDir = StandaloneServerHost.ResolveAndMigrateStateDirectory(serverDir, dataDir, log: null);
            (bool hasLocalDb, DateTimeOffset? dbModifiedUtc) = CloudSaveSyncService.ProbeLocalStateDirectory(stateDir);
            CloudSaveSummary? serverSummary = !string.IsNullOrWhiteSpace(activeServerBase)
                ? await CloudSaveSyncService.TryFetchLocalSaveSummaryFromServerAsync(_saveBackupHttp, activeServerBase, playerName, timeoutCts.Token)
                : null;

            var localMeta = new LocalSaveMetadataSnapshot
            {
                HasLocalSave = hasLocalDb || (serverSummary != null && serverSummary.HasAnyProgress),
                LocalModifiedAtUtc = dbModifiedUtc,
                Summary = serverSummary ?? new CloudSaveSummary()
            };

            AutoSyncDecision<AutoSyncUploadAction> decision = CloudSaveAutoSyncPolicy.EvaluatePostExitUpload(
                autoSyncEnabled: true,
                session: session,
                cloudLatest: status.Latest,
                local: localMeta);

            AppendLog($"[云存档] 退出后自动上传判定：{decision.Action}（{decision.ReasonCode}）");

            if (decision.Action is AutoSyncUploadAction.SkipDisabled or AutoSyncUploadAction.SkipNoLocalSave or AutoSyncUploadAction.SkipNoLocalChanges)
            {
                return;
            }

            bool forceOverwrite = false;
            long? expectedBaseRev = session.LastSyncedRevision;

            if (decision.Action == AutoSyncUploadAction.AskUserConflict)
            {
                bool userApproved = AskPostExitConflictOverwriteOnUiThread(status.Latest, localMeta, decision.FriendlyMessage);
                if (!userApproved || IsClosingOrDisposed)
                {
                    AppendLog("[云存档] 退出后检测到云端冲突，玩家选择暂不上传以保护云端存档。");
                    return;
                }
                forceOverwrite = true;
                expectedBaseRev = status.Latest?.Revision ?? session.LastSyncedRevision;
            }

            // 上传前先在本地留存自动快照
            string preUpSnap = SaveBackupService.TryCreateAutoLocalSnapshot(stateDir, playerName, "auto_before_upload");
            if (!string.IsNullOrEmpty(preUpSnap))
            {
                AppendLog($"[云存档] 上传前已留存本机备份：{Path.GetFileName(preUpSnap)}");
            }

            string tempZipPath = Path.Combine(Path.GetTempPath(), $"bazaar_autosync_up_{Guid.NewGuid():N}{SaveBackupService.BackupFileExtension}");
            try
            {
                SaveBackupOperationResult exportRes = !string.IsNullOrWhiteSpace(activeServerBase) &&
                    (mode is ServerMode.PresetRemote or ServerMode.CustomServer || _standaloneHost.IsManagedServerRunning)
                    ? await SaveBackupService.ExportFromServerAsync(_saveBackupHttp, activeServerBase, playerName, tempZipPath, timeoutCts.Token)
                    : SaveBackupService.ExportOfflineStandaloneBackup(stateDir, tempZipPath, _preferences, playerName, LauncherConstants.HubVersion);

                if (!exportRes.Success)
                {
                    AppendLog($"[云存档] 退出后导出待上传存档失败：{exportRes.Message}");
                    return;
                }

                CloudSaveSummary effectiveSummary = localMeta.Summary.HasKnownStats
                    ? localMeta.Summary
                    : CloudSaveSyncService.ExtractSummaryFromBackupZip(tempZipPath);

                CloudSaveUploadResult uploadRes = await _cloudSaveService.UploadCloudSaveAsync(
                    tempZipPath,
                    expectedBaseRevision: expectedBaseRev,
                    forceOverwrite: forceOverwrite,
                    summary: effectiveSummary,
                    ct: timeoutCts.Token);

                if (uploadRes.IsConflict && !forceOverwrite && !IsClosingOrDisposed)
                {
                    CloudSaveSlotInfo? remoteLatest = uploadRes.Latest ?? status.Latest;
                    bool userApproved = AskPostExitConflictOverwriteOnUiThread(
                        remoteLatest,
                        new LocalSaveMetadataSnapshot
                        {
                            HasLocalSave = true,
                            LocalModifiedAtUtc = DateTimeOffset.UtcNow,
                            Summary = effectiveSummary
                        },
                        "刚才另一台设备上传了新存档，为避免覆盖已暂停自动上传。");
                    if (userApproved && !IsClosingOrDisposed)
                    {
                        uploadRes = await _cloudSaveService.UploadCloudSaveAsync(
                            tempZipPath,
                            expectedBaseRevision: remoteLatest?.Revision,
                            forceOverwrite: true,
                            summary: effectiveSummary,
                            ct: timeoutCts.Token);
                    }
                    else
                    {
                        AppendLog("[云存档] 检测到并发新档，已取消本次自动上传以保护云端存档。");
                        return;
                    }
                }

                if (uploadRes.Ok)
                {
                    AppendLog($"[云存档] 游戏退出后已自动上传最新存档到云端（版本 #{uploadRes.Revision}）。");
                    if (IsHandleCreated && !IsClosingOrDisposed)
                    {
                        try
                        {
                            BeginInvoke(() =>
                            {
                                if (!IsClosingOrDisposed)
                                {
                                    _launchPage.SetCloudSaveHasNewerBadge(false, null);
                                    _launchPage.SetLaunchBusy(false, "游戏已退出，最新进度已自动上传到云端。", 100);
                                }
                            });
                        }
                        catch { }
                    }
                }
                else
                {
                    AppendLog($"[云存档] 退出后自动上传未成功：{uploadRes.Message}");
                }
            }
            finally
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppendLog($"[云存档] 退出后自动上传异常：{ex.Message}");
        }
        finally
        {
            _isBusySaveOperation = false;
        }
    }

    private bool AskPostExitConflictOverwriteOnUiThread(
        CloudSaveSlotInfo? cloudLatest,
        LocalSaveMetadataSnapshot localMeta,
        string reason)
    {
        if (IsClosingOrDisposed || !IsHandleCreated) return false;
        try
        {
            return (bool)Invoke(() =>
            {
                if (IsClosingOrDisposed) return false;
                string cloudInfo = cloudLatest != null
                    ? $"• 云端存档：{cloudLatest.FormatLocalTime()} · {cloudLatest.FormatDeviceDisplay()}\n  进度：{cloudLatest.Summary.FormatDisplayLine()}"
                    : "• 云端已有其他设备的存档";
                string localInfo = $"• 本机存档：{localMeta.Summary.FormatDisplayLine()}";

                DialogResult res = MessageBox.Show(
                    this,
                    $"{reason}\n\n{cloudInfo}\n{localInfo}\n\n" +
                    "是否仍要用当前电脑的存档覆盖云端？（原云端存档会自动保留在「上一版」，随时可恢复）",
                    "自动同步云存档冲突确认",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                return res == DialogResult.Yes;
            });
        }
        catch
        {
            return false;
        }
    }

    private void OpenCloudSaveDialog()
    {
        if (IsClosingOrDisposed || _isBusySaveOperation) return;

        using var dlg = new CloudSaveDialog(
            cloudSaveService: _cloudSaveService,
            defaultUsername: _launchPage.PlayerNameInput,
            initialAutoSyncEnabled: _preferences.AutoSyncCloudSave,
            resolveServerBase: ResolveCloudSaveServerBase,
            onUploadAsync: UploadCurrentSaveToCloudAsync,
            onRestoreAsync: RestoreSaveFromCloudAsync,
            onAutoSyncChanged: enabled =>
            {
                if (!IsClosingOrDisposed)
                {
                    SetAutoSyncCloudSavePreference(enabled);
                }
            },
            onNewerBadgeChanged: (hasNewer, tip) =>
            {
                if (!IsClosingOrDisposed)
                {
                    _launchPage.SetCloudSaveHasNewerBadge(hasNewer, tip);
                }
            });
        dlg.ShowDialog(this);
    }

    private async Task<CloudSaveUploadResult> UploadCurrentSaveToCloudAsync(
        CloudSaveSlotInfo? currentCloudLatest,
        Func<string, string, bool> confirmPrompt,
        CancellationToken ct)
    {
        if (IsClosingOrDisposed || _isBusySaveOperation)
        {
            return new CloudSaveUploadResult { Ok = false, Message = "当前有其他存档操作正在进行，请稍后再试。" };
        }

        _isBusySaveOperation = true;
        _launchPage.SetSaveBackupBusy(true);
        _diagPage.SetSaveBackupBusy(true);

        string tempZipPath = Path.Combine(Path.GetTempPath(), $"bazaar_cloud_pack_{Guid.NewGuid():N}{SaveBackupService.BackupFileExtension}");
        try
        {
            SaveBackupOperationResult exportRes = await ExportCurrentSaveToFileAsync(tempZipPath, ct);
            if (!exportRes.Success)
            {
                return new CloudSaveUploadResult { Ok = false, Message = exportRes.Message };
            }

            CloudSaveSummary localSummary = CloudSaveSyncService.ExtractSummaryFromBackupZip(tempZipPath);

            // 防手滑保护：云端已有进度而本机明确是 0 场新档时二次确认
            if (currentCloudLatest != null &&
                currentCloudLatest.Summary.HasAnyProgress &&
                localSummary.HasKnownStats &&
                !localSummary.HasAnyProgress)
            {
                string warnText =
                    $"云端已有存档记录：\n" +
                    $"· 上传时间：{currentCloudLatest.FormatLocalTime()}（{currentCloudLatest.FormatDeviceDisplay()}）\n" +
                    $"· 存档进度：{currentCloudLatest.Summary.FormatDisplayLine()}\n\n" +
                    $"但当前电脑看起来还是 0 场新存档。\n" +
                    $"确定要用当前电脑的存档覆盖云端吗？（原云端存档会自动保留在「上一版」，随时可以恢复）";
                if (!confirmPrompt("确认覆盖云端存档", warnText))
                {
                    return new CloudSaveUploadResult { Ok = false, Message = "已取消上传。" };
                }
            }

            AppendLog("[云存档] 正在加密并上传当前存档到云端...");
            CloudSaveUploadResult uploadRes = await _cloudSaveService.UploadCloudSaveAsync(
                tempZipPath,
                expectedBaseRevision: null,
                forceOverwrite: false,
                summary: localSummary,
                ct: ct);

            if (uploadRes.IsConflict)
            {
                CloudSaveSlotInfo? remoteLatest = uploadRes.Latest ?? currentCloudLatest;
                string remoteInfo = remoteLatest != null
                    ? $"· 上传时间：{remoteLatest.FormatLocalTime()}（{remoteLatest.FormatDeviceDisplay()}）\n· 存档进度：{remoteLatest.Summary.FormatDisplayLine()}"
                    : "· 另一台设备上传了较新的云端存档";
                string conflictText =
                    $"检测到另一台设备上传了新存档：\n{remoteInfo}\n\n" +
                    $"当前电脑进度：{localSummary.FormatDisplayLine()}\n\n" +
                    $"确定要用当前电脑的存档覆盖云端吗？（云端旧档会自动保留在「上一版」，随时可恢复）";

                if (!confirmPrompt("检测到另一台设备上传了新存档", conflictText))
                {
                    return new CloudSaveUploadResult
                    {
                        Ok = false,
                        IsConflict = true,
                        Latest = uploadRes.Latest,
                        Previous = uploadRes.Previous,
                        Message = "已取消覆盖，可先点击「从云端恢复」同步另一台设备的最新进度。"
                    };
                }

                AppendLog("[云存档] 玩家确认覆盖云端存档，正在重新上传...");
                uploadRes = await _cloudSaveService.UploadCloudSaveAsync(
                    tempZipPath,
                    expectedBaseRevision: remoteLatest?.Revision,
                    forceOverwrite: true,
                    summary: localSummary,
                    ct: ct);
            }

            AppendLog(uploadRes.Ok
                ? $"[云存档] 上传成功（版本 #{uploadRes.Revision}）。"
                : $"[云存档] 上传未完成：{uploadRes.Message}");

            if (uploadRes.Ok && !IsClosingOrDisposed)
            {
                _launchPage.SetCloudSaveHasNewerBadge(false, null);
            }

            return uploadRes;
        }
        catch (OperationCanceledException)
        {
            return new CloudSaveUploadResult { Ok = false, Message = "已取消上传。" };
        }
        catch (Exception ex)
        {
            AppendLog($"[云存档] 上传异常：{ex.Message}");
            return new CloudSaveUploadResult { Ok = false, Message = "上传云存档失败，请检查网络后重试。" };
        }
        finally
        {
            try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            _isBusySaveOperation = false;
            if (!IsClosingOrDisposed)
            {
                _launchPage.SetSaveBackupBusy(false);
                _diagPage.SetSaveBackupBusy(false);
            }
        }
    }

    private async Task<(bool Ok, bool AuthExpired, string Message)> RestoreSaveFromCloudAsync(
        string slot,
        CloudSaveSlotInfo? slotPreview,
        Func<string, string, bool> confirmPrompt,
        CancellationToken ct)
    {
        if (IsClosingOrDisposed || _isBusySaveOperation)
        {
            return (false, false, "当前有其他存档操作正在进行，请稍后再试。");
        }

        if (UpdateSyncService.IsGameProcessRunning())
        {
            return (false, false, "检测到《The Bazaar》游戏正在运行，请先完全关闭游戏后再从云端恢复存档。");
        }

        bool isPrevious = string.Equals(slot, "previous", StringComparison.OrdinalIgnoreCase);
        string title = isPrevious ? "确认恢复云端上一版" : "确认从云端恢复存档";
        string previewBlock = slotPreview != null
            ? $"· 上传时间：{slotPreview.FormatLocalTime()}\n" +
              $"· 来源设备：{slotPreview.FormatDeviceDisplay()}\n" +
              $"· 存档进度：{slotPreview.Summary.FormatDisplayLine()}\n\n"
            : string.Empty;
        string confirmBody =
            (isPrevious ? "即将把本机存档恢复为云端上一版备份：\n" : "即将从云端恢复最新存档到当前电脑：\n") +
            previewBlock +
            "恢复前会自动为你当前的本机存档留存一份安全备份，并保留原排位与昵称。\n\n确认立即恢复吗？";

        if (!confirmPrompt(title, confirmBody))
        {
            return (false, false, "已取消恢复。");
        }

        _isBusySaveOperation = true;
        _launchPage.SetSaveBackupBusy(true);
        _diagPage.SetSaveBackupBusy(true);

        string tempZipPath = Path.Combine(Path.GetTempPath(), $"bazaar_cloud_restore_{Guid.NewGuid():N}{SaveBackupService.BackupFileExtension}");
        try
        {
            AppendLog(isPrevious ? "[云存档] 正在下载并解密云端上一版存档..." : "[云存档] 正在下载并解密云端最新存档...");
            CloudSaveDownloadResult dlRes = await _cloudSaveService.DownloadCloudSaveAsync(slot, tempZipPath, ct);
            if (!dlRes.Ok)
            {
                AppendLog($"[云存档] 下载失败：{dlRes.Message}");
                return (false, dlRes.AuthExpired, dlRes.Message);
            }

            SaveBackupInspectionResult inspect = SaveBackupService.InspectAndValidateBackupZip(tempZipPath);
            if (!inspect.IsValid)
            {
                AppendLog($"[云存档] 云端存档校验未通过：{inspect.ErrorMessage}");
                return (false, false, "下载的云端存档核对未通过，已中止恢复。请重试，或尝试「恢复上一版」。");
            }

            SaveBackupOperationResult? importRes = await ImportValidatedSaveZipAsync(tempZipPath, inspect, ct);
            if (importRes == null || IsClosingOrDisposed)
            {
                return (false, false, "已取消恢复。");
            }

            RefreshSaveDirectoryDisplay();
            if (importRes.Success)
            {
                if (!isPrevious && dlRes.SlotInfo != null && dlRes.SlotInfo.Revision > 0)
                {
                    CloudSaveSummary restoredSum = dlRes.SlotInfo.Summary.HasKnownStats
                        ? dlRes.SlotInfo.Summary
                        : CloudSaveSyncService.ExtractSummaryFromBackupZip(tempZipPath);
                    _cloudSaveService.UpdateLastSyncedBaseline(dlRes.SlotInfo.Revision, restoredSum, DateTimeOffset.UtcNow);
                }
                if (!isPrevious && !IsClosingOrDisposed)
                {
                    _launchPage.SetCloudSaveHasNewerBadge(false, null);
                }
                AppendLog($"[云存档] 恢复完成：{importRes.Message}");
                string warnBlock = importRes.Warnings.Count > 0
                    ? "\n\n提示：\n- " + string.Join("\n- ", importRes.Warnings)
                    : string.Empty;
                return (true, false, importRes.Message + warnBlock);
            }

            AppendLog($"[云存档] 恢复失败：{importRes.Message}");
            return (false, false, importRes.Message);
        }
        catch (OperationCanceledException)
        {
            return (false, false, "已取消恢复。");
        }
        catch (Exception ex)
        {
            AppendLog($"[云存档] 恢复异常：{ex.Message}");
            return (false, false, "恢复云端存档时出现异常，请稍后重试。");
        }
        finally
        {
            try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            _isBusySaveOperation = false;
            if (!IsClosingOrDisposed)
            {
                _launchPage.SetSaveBackupBusy(false);
                _diagPage.SetSaveBackupBusy(false);
            }
        }
    }

    private void OpenSaveTransferDialog()
    {
        if (IsClosingOrDisposed || _isBusySaveOperation) return;

        using var dlg = new SaveTransferDialog(
            onSendAsync: SendSaveByTransferCodeAsync,
            onReceiveAsync: ReceiveSaveByTransferCodeAsync);
        dlg.ShowDialog(this);
    }

    private async Task<SaveTransferSendResult> SendSaveByTransferCodeAsync(CancellationToken ct)
    {
        if (IsClosingOrDisposed || _isBusySaveOperation)
        {
            return new SaveTransferSendResult { Ok = false, Message = "当前有其他存档任务正在执行，请稍后再试。" };
        }

        string? transferServerBase = ResolveOssApiServerBase();
        if (string.IsNullOrWhiteSpace(transferServerBase))
        {
            return new SaveTransferSendResult
            {
                Ok = false,
                Message = "当前未连接到在线服务器，无法使用口令传存档。请先切换到线上服，或使用「导出存档」手动传送文件。"
            };
        }

        _isBusySaveOperation = true;
        _launchPage.SetSaveBackupBusy(true);
        _diagPage.SetSaveBackupBusy(true);

        string tempZipPath = Path.Combine(Path.GetTempPath(), $"bazaar_transfer_pack_{Guid.NewGuid():N}{SaveBackupService.BackupFileExtension}");
        try
        {
            SaveBackupOperationResult exportRes = await ExportCurrentSaveToFileAsync(tempZipPath, ct);
            if (!exportRes.Success)
            {
                return new SaveTransferSendResult { Ok = false, Message = exportRes.Message };
            }

            AppendLog("[口令传存档] 正在加密并上传当前存档...");
            SaveTransferSendResult sendRes = await SaveTransferCryptoService.SendSaveArchiveAsync(
                _saveTransferHttp,
                transferServerBase,
                tempZipPath,
                sourcePlatform: "pc",
                ct: ct);

            AppendLog(sendRes.Ok
                ? $"[口令传存档] 上传成功，提取码：{sendRes.TransferCode}（24 小时内有效）"
                : $"[口令传存档] 上传失败：{sendRes.Message}");
            return sendRes;
        }
        catch (OperationCanceledException)
        {
            return new SaveTransferSendResult { Ok = false, Message = "已取消发送存档。" };
        }
        catch (Exception ex)
        {
            AppendLog($"[口令传存档] 发送异常：{ex.Message}");
            return new SaveTransferSendResult { Ok = false, Message = $"发送存档失败：{ex.Message}" };
        }
        finally
        {
            try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            _isBusySaveOperation = false;
            if (!IsClosingOrDisposed)
            {
                _launchPage.SetSaveBackupBusy(false);
                _diagPage.SetSaveBackupBusy(false);
            }
        }
    }

    private async Task<(bool Ok, string Message)> ReceiveSaveByTransferCodeAsync(string rawCode, CancellationToken ct)
    {
        if (IsClosingOrDisposed || _isBusySaveOperation)
        {
            return (false, "当前有其他存档任务正在执行，请稍后再试。");
        }

        if (UpdateSyncService.IsGameProcessRunning())
        {
            return (false, "检测到《The Bazaar》游戏正在运行，请先完全关闭游戏后再接收存档。");
        }

        if (!SaveTransferCryptoService.TryParseFullTransferCode(rawCode, out _, out _, out string parseErr))
        {
            return (false, parseErr);
        }

        string? transferServerBase = ResolveOssApiServerBase();
        if (string.IsNullOrWhiteSpace(transferServerBase))
        {
            return (false, "当前未连接到在线服务器，无法使用口令接收存档。请先切换到线上服，或使用「导入存档」选择本地文件。");
        }

        _isBusySaveOperation = true;
        _launchPage.SetSaveBackupBusy(true);
        _diagPage.SetSaveBackupBusy(true);

        string tempZipPath = Path.Combine(Path.GetTempPath(), $"bazaar_transfer_recv_{Guid.NewGuid():N}{SaveBackupService.BackupFileExtension}");
        try
        {
            AppendLog("[口令传存档] 正在下载并本地解密存档...");
            SaveTransferReceiveResult recvRes = await SaveTransferCryptoService.ReceiveSaveArchiveAsync(
                _saveTransferHttp,
                transferServerBase,
                rawCode,
                tempZipPath,
                ct);
            if (!recvRes.Ok)
            {
                AppendLog($"[口令传存档] 接收失败：{recvRes.Message}");
                return (false, recvRes.Message);
            }

            SaveBackupInspectionResult inspect = SaveBackupService.InspectAndValidateBackupZip(tempZipPath);
            if (!inspect.IsValid)
            {
                AppendLog($"[口令传存档] 存档内容校验未通过：{inspect.ErrorMessage}");
                return (false, $"收到的存档文件校验未通过：{inspect.ErrorMessage}");
            }

            string kindText = inspect.HasPortableAccountJson && inspect.HasStandaloneDb
                ? "跨端存档 + 单机库"
                : (inspect.HasPortableAccountJson ? "跨端通用存档（PC / 手机通用）" : "PC 单机存档");
            string playerDisplay = string.IsNullOrWhiteSpace(inspect.PlayerName) ? "未记录" : inspect.PlayerName;
            string timeDisplay = string.IsNullOrWhiteSpace(inspect.ExportedAtUtc) ? "未知" : inspect.ExportedAtUtc;

            DialogResult confirm = MessageBox.Show(
                this,
                $"已成功下载并校验对方分享的存档：\n" +
                $"· 存档类型：{kindText}\n" +
                $"· 导出昵称：{playerDisplay}\n" +
                $"· 导出时间：{timeDisplay}\n\n" +
                "导入前系统会自动备份你当前的旧存档，并自动保留原排位与进度。\n\n确认立即导入吗？",
                "确认导入接收到的存档",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (confirm != DialogResult.Yes || IsClosingOrDisposed)
            {
                return (false, "已取消导入。");
            }

            SaveBackupOperationResult? importRes = await ImportValidatedSaveZipAsync(tempZipPath, inspect, ct);
            if (importRes == null || IsClosingOrDisposed)
            {
                return (false, "导入已取消。");
            }

            RefreshSaveDirectoryDisplay();
            if (importRes.Success)
            {
                AppendLog($"[口令传存档] 导入完成：{importRes.Message}");
                string warnBlock = importRes.Warnings.Count > 0
                    ? "\n\n提示：\n- " + string.Join("\n- ", importRes.Warnings)
                    : string.Empty;
                return (true, importRes.Message + warnBlock);
            }

            AppendLog($"[口令传存档] 导入失败：{importRes.Message}");
            return (false, importRes.Message);
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消接收存档。");
        }
        catch (Exception ex)
        {
            AppendLog($"[口令传存档] 接收异常：{ex.Message}");
            return (false, $"接收存档失败：{ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            _isBusySaveOperation = false;
            if (!IsClosingOrDisposed)
            {
                _launchPage.SetSaveBackupBusy(false);
                _diagPage.SetSaveBackupBusy(false);
            }
        }
    }

    private static void OpenDirectorySafely(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = dirPath,
                UseShellExecute = true
            });
        }
        catch
        {
            // 忽略打开资源管理器失败
        }
    }

    private Task OpenWorkshopInBrowserAsync()
        => OpenServerWebToolInBrowserAsync("/workshop/", "创意工坊编辑器");

    private Task OpenPlannerInBrowserAsync()
        => OpenServerWebToolInBrowserAsync("/planner/", "种子与每日对手编排台");

    private async Task OpenServerWebToolInBrowserAsync(string subPath, string displayName)
    {
        if (IsClosingOrDisposed) return;
        _workshopPlannerPage.SetOpeningBusy(true);
        try
        {
            ServerMode mode = _launchPage.SelectedMode;
            string serverBase = ResolveActiveServerBase(mode);

            if (mode == ServerMode.PureOfficial || string.IsNullOrWhiteSpace(serverBase))
            {
                DialogResult choice = MessageBox.Show(
                    this,
                    $"当前处于「纯净官方原版」模式。是否自动拉起本机单机服务器并打开 {displayName}（{_standaloneHost.ActiveBaseUrl}{subPath}）？",
                    $"打开{displayName}",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (choice != DialogResult.Yes || IsClosingOrDisposed) return;
                mode = ServerMode.LocalStandalone;
                serverBase = _standaloneHost.ActiveBaseUrl;
            }

            if (mode == ServerMode.LocalStandalone)
            {
                // 单机模式统一走 EnsureStartedAsync，完整具备复用健康实例与 8080 第三方占口自动避让能力
                AppendLog($"[工坊与编排] 正在校验/拉起本地单机服务端以承载 {subPath} {displayName}...");
                (bool ready, string msg) = await _standaloneHost.EnsureStartedAsync(
                    StandaloneServerHost.DefaultStandalonePort,
                    AppendLog,
                    _formCts.Token,
                    _gameInstall?.GameDirectory);
                if (IsClosingOrDisposed) return;
                RefreshStandaloneStatusUi();
                if (!ready)
                {
                    MessageBox.Show(this, $"无法启动本地单机服务端：\n{msg}", $"{displayName}启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                if (_gameInstall?.IsValidGameInstall == true)
                {
                    SaveClientConfigFromUi(showFeedback: false);
                }
                serverBase = _standaloneHost.ActiveBaseUrl;
            }

            string targetUrl = $"{serverBase.TrimEnd('/')}{subPath}";
            AppendLog($"[工坊与编排] 正在外部浏览器打开{displayName}：{targetUrl}");
            Process.Start(new ProcessStartInfo(targetUrl) { UseShellExecute = true });
        }
        catch (OperationCanceledException) when (IsClosingOrDisposed)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosingOrDisposed)
            {
                AppendLog($"[错误] 打开{displayName}失败：{ex.Message}");
                MessageBox.Show(this, $"打开{displayName}失败：{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            if (!IsClosingOrDisposed)
            {
                _workshopPlannerPage.SetOpeningBusy(false);
            }
        }
    }

    private static (Bitmap? BrandBitmap, Icon? WindowIcon) LoadEmbeddedBrandIcons()
    {
        Bitmap? bmp = null;
        Icon? ico = null;
        try
        {
            Assembly asm = typeof(MainForm).Assembly;
            using Stream? pngStream = asm.GetManifestResourceStream("BazaarHub.Resources.brand_icon.png");
            if (pngStream != null)
            {
                using var ms = new MemoryStream();
                pngStream.CopyTo(ms);
                ms.Position = 0;
                using var tmp = Image.FromStream(ms);
                bmp = new Bitmap(tmp);
            }
            using Stream? icoStream = asm.GetManifestResourceStream("BazaarHub.Resources.app.ico");
            if (icoStream != null)
            {
                using var ms = new MemoryStream();
                icoStream.CopyTo(ms);
                ms.Position = 0;
                ico = new Icon(ms);
            }
        }
        catch
        {
            // 资源加载异常时安全回退矢量星徽，不影响窗体启动
        }
        return (bmp, ico);
    }

    private void PaintBrandHeader(object? sender, PaintEventArgs e)
    {
        if (sender is not Control panel) return;
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        int padX = HubTheme.Scale(panel, 14);
        int embSz = HubTheme.Scale(panel, 40);
        int embY = (panel.Height - embSz) / 2;

        RectangleF emblem = new(padX, embY, embSz, embSz);
        Bitmap? brandBmp = _brandIconBitmap;
        if (brandBmp != null)
        {
            g.DrawImage(brandBmp, emblem);
        }
        else
        {
            using (var path = HubTheme.CreateRoundedRectPath(emblem, HubTheme.ScaleF(panel, 11)))
            using (var fill = new LinearGradientBrush(emblem, HubTheme.GoldBright, HubTheme.GoldDark, LinearGradientMode.ForwardDiagonal))
            {
                g.FillPath(fill, path);
                using var rim = new Pen(Color.FromArgb(120, 255, 250, 232), 1f);
                g.DrawPath(rim, path);
            }
        }

        int textX = padX + embSz + HubTheme.Scale(panel, 10);
        int textW = Math.Max(40, panel.Width - textX - HubTheme.Scale(panel, 6));
        TextRenderer.DrawText(
            g,
            "大盗扎",
            HubTheme.FontBrand,
            new Rectangle(textX, embY + 1, textW, HubTheme.Scale(panel, 22)),
            HubTheme.GoldLight,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

        TextRenderer.DrawText(
            g,
            "DADAOZHA 自建服启动器",
            HubTheme.FontSmall,
            new Rectangle(textX, embY + HubTheme.Scale(panel, 23), textW, HubTheme.Scale(panel, 18)),
            HubTheme.TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

        using var sep = new Pen(HubTheme.BorderHairline, 1f);
        g.DrawLine(sep, padX, panel.Height - 1, panel.Width - padX, panel.Height - 1);
    }

    private void OnMainFormClosing(object? sender, FormClosingEventArgs e)
    {
        // D7-P1-03：本地托管单机服运行中时弹出关窗确认，防止误关启动器导致正在进行的单机对局断线
        if (!_skipCloseConfirmForRestart && e.CloseReason == CloseReason.UserClosing && _standaloneHost.IsManagedServerRunning)
        {
            bool gameRunning = UpdateSyncService.IsGameProcessRunning();
            string warnBody = gameRunning
                ? "检测到《The Bazaar》游戏进程与本启动器托管的本地单机服务端均正在运行！\n\n现在关闭启动器将立即优雅停止本地单机服务端并导致当前对局断线（存档将自动落盘保留）。\n\n确定要停止单机服务端并关闭启动器吗？"
                : "本启动器托管的本地单机服务端仍在运行中。\n\n关闭启动器将优雅发送停止信号触发 SQLite WAL 刷盘保存存档并退出服务端。\n\n确定要停止服务端并关闭启动器吗？";

            DialogResult choice = MessageBox.Show(
                this,
                warnBody,
                "确认停止本地单机服务端并退出",
                MessageBoxButtons.YesNo,
                gameRunning ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);

            if (choice != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        _isClosing = true;
        try
        {
            _formCts.Cancel();
        }
        catch
        {
            // 忽略窗体关闭时的取消竞态异常
        }

        if (_perfOptionsEditedInHub && !_perfPage.IsDisposed)
        {
            _preferences.PerformanceOptions = _perfPage.CollectOptions();
        }
        SavePreferencesQuietly();
        _standaloneHost.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _isClosing = true;
            try { _formCts.Cancel(); } catch { }
        }

        base.Dispose(disposing);

        if (disposing && !_resourcesDisposed)
        {
            _resourcesDisposed = true;

            Bitmap? bmp = _brandIconBitmap;
            _brandIconBitmap = null;
            bmp?.Dispose();

            Icon? ico = _appWindowIcon;
            _appWindowIcon = null;
            ico?.Dispose();

            _qqCopyResetTimer.Stop();
            _qqCopyResetTimer.Dispose();
            _toolTip.Dispose();
            _standaloneHost.Dispose();
            _probeService.Dispose();
            _syncService.Dispose();
            _communityClient.Dispose();
            _ossUpdateService.Dispose();
            _cloudSaveService.Dispose();
            _saveBackupHttp.Dispose();
            _saveTransferHttp.Dispose();
            _modePersistLock.Dispose();
            _formCts.Dispose();
        }
    }

    /// <summary>
    /// 发现新版本确认暗金弹窗（极简人话，零工程术语）。
    /// </summary>
    private sealed class OnlineUpdateConfirmDialog : Form
    {
        public OnlineUpdateConfirmDialog(OssUpdateCheckResult check, bool hasGameDir, bool needsGameDir)
        {
            SuspendLayout();
            Text = $"发现新版本 v{check.LatestVersion}";
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            KeyPreview = true;
            BackColor = HubTheme.BgWindow;
            ForeColor = HubTheme.TextPrimary;
            Font = HubTheme.FontBody;
            DoubleBuffered = true;
            ClientSize = new Size(580, 420);

            HandleCreated += (_, _) => HubTheme.ApplyDarkWindowChrome(this);
            KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Escape)
                {
                    DialogResult = DialogResult.Cancel;
                    Close();
                }
            };

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = HubTheme.BgWindow,
                Padding = new Padding(20, 18, 20, 18),
                Margin = new Padding(0)
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var lblTitle = new Label
            {
                Text = $"发现新版本 v{check.LatestVersion}",
                Font = HubTheme.FontPageTitle,
                ForeColor = HubTheme.GoldLight,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };

            string sizeText = check.TotalDownloadBytes > 0
                ? $"，约需下载 {UpdateSyncService.FormatBytes(check.TotalDownloadBytes)}"
                : string.Empty;
            string subLine = $"当前版本 v{check.CurrentVersion} → 最新版本 v{check.LatestVersion} · 共 {check.ChangedFiles.Count} 个变更文件{sizeText}";
            if (needsGameDir && !hasGameDir)
            {
                subLine += "\n提示：请先在首页定位游戏安装目录，才能更新游戏内文件。";
            }

            var lblSummary = new Label
            {
                Text = subLine,
                Font = HubTheme.FontSmall,
                ForeColor = needsGameDir && !hasGameDir ? HubTheme.StatusYellow : HubTheme.TextSecondary,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 12)
            };
            HubDpiLayout.BindResponsiveWrap(lblSummary, root);

            var notesCard = new GoldCardPanel
            {
                Dock = DockStyle.Fill,
                CornerRadius = 10,
                Padding = new Padding(12),
                Margin = new Padding(0, 0, 0, 14)
            };

            var txtNotes = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None,
                BackColor = HubTheme.Surface2,
                ForeColor = HubTheme.TextPrimary,
                Font = HubTheme.FontBody,
                Dock = DockStyle.Fill,
                Text = string.IsNullOrWhiteSpace(check.ReleaseNotesZh)
                    ? "本次更新包含最新功能改进与问题修复，点击下方「立即更新」即可一键升级。"
                    : check.ReleaseNotesZh.Replace("\r\n", "\n").Replace("\n", Environment.NewLine)
            };
            HubTheme.ApplyDarkScrollBar(txtNotes);
            notesCard.Controls.Add(txtNotes);

            var btnRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            btnRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var btnLater = new GoldButton
            {
                Text = "稍后再说",
                Variant = GoldButtonVariant.SubtleDark,
                AutoSize = true,
                LogicalMinWidth = 108,
                LogicalMinHeight = 38,
                Margin = new Padding(0, 2, 10, 2)
            };
            btnLater.Click += (_, _) =>
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            var btnUpdate = new GoldButton
            {
                Text = "立即更新",
                Variant = GoldButtonVariant.PrimaryGold,
                Icon = HubIconKind.Download,
                AutoSize = true,
                LogicalMinWidth = 126,
                LogicalMinHeight = 38,
                Margin = new Padding(0, 2, 0, 2)
            };
            btnUpdate.Click += (_, _) =>
            {
                DialogResult = DialogResult.OK;
                Close();
            };

            btnRow.Controls.Add(btnLater, 1, 0);
            btnRow.Controls.Add(btnUpdate, 2, 0);

            root.Controls.Add(lblTitle, 0, 0);
            root.Controls.Add(lblSummary, 0, 1);
            root.Controls.Add(notesCard, 0, 2);
            root.Controls.Add(btnRow, 0, 3);
            Controls.Add(root);

            AutoScaleDimensions = HubDpiLayout.BaseDpiDimensions;
            AutoScaleMode = AutoScaleMode.Dpi;
            ResumeLayout(false);
            PerformLayout();

            HubDpiLayout.ApplyClampedBounds(
                this,
                logicalPreferredSize: new Size(580, 420),
                logicalMinSize: new Size(460, 340),
                isClientSize: true);
        }
    }

    /// <summary>
    /// 「口令传存档」现代暗金弹窗（支持发送到手机/其他电脑、输入口令接收并导入）。
    /// </summary>
    private sealed class SaveTransferDialog : Form
    {
        private readonly Func<CancellationToken, Task<SaveTransferSendResult>> _onSendAsync;
        private readonly Func<string, CancellationToken, Task<(bool Ok, string Message)>> _onReceiveAsync;
        private readonly CancellationTokenSource _dialogCts = new();
        private readonly System.Windows.Forms.Timer _copyResetTimer = new() { Interval = 2400 };
        private readonly Font _codeBigFont;

        private readonly GoldButton _btnSend;
        private readonly Panel _sendCodePanel;
        private readonly Label _lblTransferCode;
        private readonly GoldButton _btnCopyCode;
        private readonly Label _lblSendHint;

        private readonly GoldTextBox _txtReceiveCode;
        private readonly GoldButton _btnReceive;
        private readonly Label _lblStatus;
        private readonly GoldButton _btnClose;

        private string _latestFullCode = string.Empty;
        private bool _busy;

        public SaveTransferDialog(
            Func<CancellationToken, Task<SaveTransferSendResult>> onSendAsync,
            Func<string, CancellationToken, Task<(bool Ok, string Message)>> onReceiveAsync)
        {
            SuspendLayout();
            _onSendAsync = onSendAsync;
            _onReceiveAsync = onReceiveAsync;
            _codeBigFont = new Font(HubTheme.FontMono.FontFamily, 18f, FontStyle.Bold);

            Text = "口令传存档";
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            KeyPreview = true;
            BackColor = HubTheme.BgWindow;
            ForeColor = HubTheme.TextPrimary;
            Font = HubTheme.FontBody;
            DoubleBuffered = true;
            ClientSize = new Size(600, 540);

            HandleCreated += (_, _) => HubTheme.ApplyDarkWindowChrome(this);
            KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Escape && !_busy)
                {
                    Close();
                }
            };

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = HubTheme.BgWindow,
                Padding = new Padding(20, 18, 20, 16),
                Margin = new Padding(0)
            };
            HubTheme.EnableDoubleBuffer(root);
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            // 头部说明
            var headerPanel = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 10)
            };
            var lblHeaderTitle = new Label
            {
                Text = "口令传存档",
                Font = HubTheme.FontPageTitle,
                ForeColor = HubTheme.GoldLight,
                Dock = DockStyle.Top,
                AutoSize = true,
                Padding = new Padding(0, 0, 0, 4)
            };
            var lblHeaderSub = new Label
            {
                Text = "在电脑和手机之间快速互传存档，全程加密保护，口令 24 小时内有效。",
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.TextSecondary,
                Dock = DockStyle.Top,
                AutoSize = true
            };
            HubDpiLayout.BindResponsiveWrap(lblHeaderSub, headerPanel);
            headerPanel.Controls.Add(lblHeaderSub);
            headerPanel.Controls.Add(lblHeaderTitle);

            // 可滚动内容舞台（确保 4K 250% 或小屏展开口令后仍可完整操作全部按钮）
            var bodyScroll = new DarkScrollPanel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 8),
                Padding = new Padding(0, 0, 4, 0)
            };
            var bodyStack = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            bodyStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            // 卡片 1：发送到手机 / 其他电脑
            var sendCard = new GoldCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Highlighted = true,
                CornerRadius = 10,
                Padding = new Padding(16, 14, 16, 14),
                Margin = new Padding(0, 0, 0, 12)
            };
            var sendLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            sendLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var sendTopRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 6)
            };
            sendTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            sendTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var sendTitleWrap = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 10, 0)
            };
            sendTitleWrap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            sendTitleWrap.Controls.Add(new Label
            {
                Text = "发送到手机 / 其他电脑",
                Font = HubTheme.FontSectionTitle,
                ForeColor = HubTheme.TextPrimary,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 2)
            }, 0, 0);
            var lblSendDesc = new Label
            {
                Text = "上传当前存档并生成 12 位口令，发给另一台设备即可导入。",
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.TextSecondary,
                AutoSize = true,
                Margin = new Padding(0)
            };
            HubDpiLayout.BindResponsiveWrap(lblSendDesc, sendTitleWrap);
            sendTitleWrap.Controls.Add(lblSendDesc, 0, 1);

            _btnSend = new GoldButton
            {
                Text = "生成口令",
                Variant = GoldButtonVariant.PrimaryGold,
                Icon = HubIconKind.Upload,
                AutoSize = true,
                LogicalMinWidth = 120,
                LogicalMinHeight = 38,
                Anchor = AnchorStyles.Right,
                Margin = new Padding(8, 2, 0, 2)
            };
            _btnSend.Click += async (_, _) => await HandleSendClickAsync();

            sendTopRow.Controls.Add(sendTitleWrap, 0, 0);
            sendTopRow.Controls.Add(_btnSend, 1, 0);
            sendLayout.Controls.Add(sendTopRow);

            // 生成后的大字口令展示区（默认隐藏，生成后显示）
            _sendCodePanel = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Visible = false,
                BackColor = HubTheme.BgInput,
                Padding = new Padding(12, 8, 12, 8),
                Margin = new Padding(0, 6, 0, 0)
            };
            var codeStack = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            codeStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var codeRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 4)
            };
            codeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            codeRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _lblTransferCode = new Label
            {
                Text = string.Empty,
                Font = _codeBigFont,
                ForeColor = HubTheme.GoldBright,
                AutoSize = true,
                Anchor = AnchorStyles.Left
            };
            _btnCopyCode = new GoldButton
            {
                Text = "一键复制",
                Variant = GoldButtonVariant.OutlineGold,
                Icon = HubIconKind.Copy,
                AutoSize = true,
                LogicalMinWidth = 108,
                LogicalMinHeight = 36,
                Anchor = AnchorStyles.Right,
                Margin = new Padding(8, 2, 0, 2)
            };
            _btnCopyCode.Click += (_, _) => CopyGeneratedCode();
            _copyResetTimer.Tick += (_, _) =>
            {
                _copyResetTimer.Stop();
                if (!IsDisposed && !_btnCopyCode.IsDisposed)
                {
                    _btnCopyCode.Variant = GoldButtonVariant.OutlineGold;
                    _btnCopyCode.Text = "一键复制";
                }
            };

            codeRow.Controls.Add(_lblTransferCode, 0, 0);
            codeRow.Controls.Add(_btnCopyCode, 1, 0);

            _lblSendHint = new Label
            {
                Text = "24 小时内有效，对方输入此口令即可直接导入并保留排位。",
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.StatusGreen,
                AutoSize = true
            };
            HubDpiLayout.BindResponsiveWrap(_lblSendHint, codeStack);

            codeStack.Controls.Add(codeRow, 0, 0);
            codeStack.Controls.Add(_lblSendHint, 0, 1);
            _sendCodePanel.Controls.Add(codeStack);
            sendLayout.Controls.Add(_sendCodePanel);
            sendCard.Controls.Add(sendLayout);

            // 卡片 2：输入口令接收存档
            var recvCard = new GoldCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 10,
                Padding = new Padding(16, 14, 16, 14),
                Margin = new Padding(0, 0, 0, 4)
            };
            var recvLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            recvLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            recvLayout.Controls.Add(new Label
            {
                Text = "输入口令接收存档",
                Font = HubTheme.FontSectionTitle,
                ForeColor = HubTheme.TextPrimary,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4)
            });
            var lblRecvHint = new Label
            {
                Text = "输入另一台设备生成的 12 位口令，下载并核对后即可直接导入并保留排位。",
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.TextSecondary,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 10)
            };
            HubDpiLayout.BindResponsiveWrap(lblRecvHint, recvLayout);
            recvLayout.Controls.Add(lblRecvHint);

            var recvInputRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            recvInputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            recvInputRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _txtReceiveCode = new GoldTextBox
            {
                Dock = DockStyle.Fill,
                Height = 38,
                PlaceholderText = "例如：K7M9P4-482916",
                Margin = new Padding(0, 1, 8, 1)
            };
            _btnReceive = new GoldButton
            {
                Text = "接收并导入",
                Variant = GoldButtonVariant.OutlineGold,
                Icon = HubIconKind.Download,
                AutoSize = true,
                LogicalMinWidth = 122,
                LogicalMinHeight = 38,
                Margin = new Padding(0, 1, 0, 1)
            };
            _btnReceive.Click += async (_, _) => await HandleReceiveClickAsync();

            recvInputRow.Controls.Add(_txtReceiveCode, 0, 0);
            recvInputRow.Controls.Add(_btnReceive, 1, 0);
            recvLayout.Controls.Add(recvInputRow);
            recvCard.Controls.Add(recvLayout);

            bodyStack.Controls.Add(sendCard);
            bodyStack.Controls.Add(recvCard);
            bodyScroll.Controls.Add(bodyStack);

            // 状态消息区
            _lblStatus = new Label
            {
                Text = "提示：导入存档前请先关闭游戏，系统会自动备份旧存档。",
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.TextSecondary,
                AutoSize = true,
                Padding = new Padding(2, 4, 2, 6),
                Margin = new Padding(0, 0, 0, 6)
            };
            HubDpiLayout.BindResponsiveWrap(_lblStatus, root);

            // 底部按钮栏
            var footerRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            footerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _btnClose = new GoldButton
            {
                Text = "关闭",
                Variant = GoldButtonVariant.SubtleDark,
                AutoSize = true,
                LogicalMinWidth = 100,
                LogicalMinHeight = 38,
                Margin = new Padding(0, 2, 0, 2)
            };
            _btnClose.Click += (_, _) => Close();
            footerRow.Controls.Add(_btnClose, 1, 0);

            root.Controls.Add(headerPanel, 0, 0);
            root.Controls.Add(bodyScroll, 0, 1);
            root.Controls.Add(_lblStatus, 0, 2);
            root.Controls.Add(footerRow, 0, 3);
            Controls.Add(root);

            AutoScaleDimensions = HubDpiLayout.BaseDpiDimensions;
            AutoScaleMode = AutoScaleMode.Dpi;
            ResumeLayout(false);
            PerformLayout();

            HubDpiLayout.ApplyClampedBounds(
                this,
                logicalPreferredSize: new Size(600, 540),
                logicalMinSize: new Size(480, 420),
                isClientSize: true);

            FormClosing += (_, _) =>
            {
                try { _dialogCts.Cancel(); } catch { }
            };
        }

        private void SetBusyState(bool busy, string? statusText = null, Color? statusColor = null)
        {
            _busy = busy;
            _btnSend.Enabled = !busy;
            _btnReceive.Enabled = !busy;
            _btnClose.Enabled = !busy;
            if (!string.IsNullOrWhiteSpace(statusText))
            {
                _lblStatus.Text = statusText;
                _lblStatus.ForeColor = statusColor ?? HubTheme.TextSecondary;
            }
        }

        private async Task HandleSendClickAsync()
        {
            if (_busy || IsDisposed) return;
            SetBusyState(true, "正在加密并上传存档，请稍候...", HubTheme.GoldLight);
            _btnSend.Text = "上传中...";
            try
            {
                SaveTransferSendResult res = await _onSendAsync(_dialogCts.Token);
                if (IsDisposed) return;

                if (res.Ok && !string.IsNullOrWhiteSpace(res.FullCode))
                {
                    _latestFullCode = res.FullCode;
                    _lblTransferCode.Text = res.FullCode;
                    _lblSendHint.Text = "24 小时内有效，对方输入此口令即可直接导入并保留排位。";
                    _sendCodePanel.Visible = true;
                    SetBusyState(false, $"已加密上传（{UpdateSyncService.FormatBytes(res.EncryptedSizeBytes)}），快把口令发给另一台设备吧。", HubTheme.StatusGreen);
                }
                else
                {
                    SetBusyState(false, res.Message, HubTheme.StatusRed);
                    MessageBox.Show(this, res.Message, "发送存档失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    SetBusyState(false, $"发送失败：{ex.Message}", HubTheme.StatusRed);
                }
            }
            finally
            {
                if (!IsDisposed)
                {
                    _btnSend.Text = string.IsNullOrEmpty(_latestFullCode) ? "生成口令" : "重新生成";
                    SetBusyState(false);
                }
            }
        }

        private async Task HandleReceiveClickAsync()
        {
            if (_busy || IsDisposed) return;
            string codeInput = _txtReceiveCode.Text.Trim();
            if (string.IsNullOrWhiteSpace(codeInput))
            {
                SetBusyState(false, "请先输入对方分享的 12 位口令（例如 K7M9P4-482916）。", HubTheme.StatusYellow);
                return;
            }

            SetBusyState(true, "正在下载并校验存档，请稍候...", HubTheme.GoldLight);
            _btnReceive.Text = "接收中...";
            try
            {
                var (ok, message) = await _onReceiveAsync(codeInput, _dialogCts.Token);
                if (IsDisposed) return;

                SetBusyState(false, message, ok ? HubTheme.StatusGreen : HubTheme.StatusRed);
                MessageBox.Show(
                    this,
                    message,
                    ok ? "存档导入成功" : "接收存档提示",
                    MessageBoxButtons.OK,
                    ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    SetBusyState(false, $"接收失败：{ex.Message}", HubTheme.StatusRed);
                }
            }
            finally
            {
                if (!IsDisposed)
                {
                    _btnReceive.Text = "接收并导入";
                    SetBusyState(false);
                }
            }
        }

        private void CopyGeneratedCode()
        {
            if (string.IsNullOrWhiteSpace(_latestFullCode)) return;
            try
            {
                Clipboard.SetText(_latestFullCode);
                _btnCopyCode.Variant = GoldButtonVariant.SuccessGreen;
                _btnCopyCode.Text = "✓ 已复制";
                _copyResetTimer.Stop();
                _copyResetTimer.Start();
            }
            catch
            {
                MessageBox.Show(this, $"无法写入剪贴板，请手动记录口令：{_latestFullCode}", "复制提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _copyResetTimer.Stop();
                _copyResetTimer.Dispose();
                _codeBigFont.Dispose();
                try { _dialogCts.Cancel(); } catch { }
                _dialogCts.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// 「☁️ 云存档」暗金弹窗（极简人话，零工程术语：支持单密码一键登录、云端进度摘要、自动同步开关、上传/恢复与回滚上一版；
    /// 全 DPI 弹性布局 + 滚动容器兜底，确保 1080p/2K/4K 100%~250% 缩放下零裁切、全部按钮完整可点）。
    /// </summary>
    private sealed class CloudSaveDialog : Form
    {
        private readonly CloudSaveSyncService _service;
        private readonly string _defaultUsername;
        private readonly Func<string?> _resolveServerBase;
        private readonly Func<CloudSaveSlotInfo?, Func<string, string, bool>, CancellationToken, Task<CloudSaveUploadResult>> _onUploadAsync;
        private readonly Func<string, CloudSaveSlotInfo?, Func<string, string, bool>, CancellationToken, Task<(bool Ok, bool AuthExpired, string Message)>> _onRestoreAsync;
        private readonly Action<bool> _onAutoSyncChanged;
        private readonly Action<bool, string?> _onNewerBadgeChanged;
        private readonly CancellationTokenSource _dialogCts = new();

        private readonly DarkScrollPanel _contentStage;
        private readonly Panel _loginView;
        private readonly Panel _accountView;

        // 未登录态控件
        private readonly GoldTextBox _txtUsername;
        private readonly Panel _pwdBoxWrap;
        private readonly TextBox _txtPassword;
        private readonly GoldButton _btnTogglePwd;
        private readonly GoldButton _btnLogin;

        // 已登录态控件
        private readonly Label _lblAccountTitle;
        private readonly GoldButton _btnRefresh;
        private readonly GoldButton _btnLogout;
        private readonly StatusPill _pillCloudState;
        private readonly Label _lblLatestTimeDevice;
        private readonly Label _lblLatestProgress;
        private readonly Label _lblPreviousSummary;
        private readonly GoldToggleSwitch _chkAutoSyncSwitch;
        private readonly GoldButton _btnUpload;
        private readonly GoldButton _btnRestoreLatest;
        private readonly GoldButton _btnRestorePrevious;

        // 底部状态与关闭
        private readonly Label _lblStatus;
        private readonly GoldButton _btnClose;

        private CloudSaveSlotInfo? _latestSlot;
        private CloudSaveSlotInfo? _previousSlot;
        private bool _busy;
        private bool _suppressAutoSyncToggle;

        public CloudSaveDialog(
            CloudSaveSyncService cloudSaveService,
            string? defaultUsername,
            bool initialAutoSyncEnabled,
            Func<string?> resolveServerBase,
            Func<CloudSaveSlotInfo?, Func<string, string, bool>, CancellationToken, Task<CloudSaveUploadResult>> onUploadAsync,
            Func<string, CloudSaveSlotInfo?, Func<string, string, bool>, CancellationToken, Task<(bool Ok, bool AuthExpired, string Message)>> onRestoreAsync,
            Action<bool> onAutoSyncChanged,
            Action<bool, string?> onNewerBadgeChanged)
        {
            SuspendLayout();
            _service = cloudSaveService;
            _defaultUsername = (defaultUsername ?? string.Empty).Trim();
            _resolveServerBase = resolveServerBase;
            _onUploadAsync = onUploadAsync;
            _onRestoreAsync = onRestoreAsync;
            _onAutoSyncChanged = onAutoSyncChanged;
            _onNewerBadgeChanged = onNewerBadgeChanged;

            Text = "☁️ 云存档";
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            KeyPreview = true;
            BackColor = HubTheme.BgWindow;
            ForeColor = HubTheme.TextPrimary;
            Font = HubTheme.FontBody;
            DoubleBuffered = true;
            ClientSize = new Size(600, 596);

            HandleCreated += (_, _) => HubTheme.ApplyDarkWindowChrome(this);
            KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Escape && !_busy)
                {
                    Close();
                }
            };

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = HubTheme.BgWindow,
                Padding = new Padding(22, 18, 22, 16),
                Margin = new Padding(0)
            };
            HubTheme.EnableDoubleBuffer(root);
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            // 头部标题
            var headerPanel = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 10)
            };
            var lblHeaderSub = new Label
            {
                Text = "电脑和手机登录同一个账号，即可安全同步排位、场次和进行中的对局。",
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.TextSecondary,
                Dock = DockStyle.Top,
                AutoSize = true
            };
            HubDpiLayout.BindResponsiveWrap(lblHeaderSub, headerPanel);
            var lblHeaderTitle = new Label
            {
                Text = "☁️ 云存档",
                Font = HubTheme.FontPageTitle,
                ForeColor = HubTheme.GoldLight,
                Dock = DockStyle.Top,
                AutoSize = true,
                Padding = new Padding(0, 0, 0, 4)
            };
            headerPanel.Controls.Add(lblHeaderSub);
            headerPanel.Controls.Add(lblHeaderTitle);

            // 中央双态可滚动舞台（彻底杜绝 4K 200%/250% 下按钮被挤出底部无法点击）
            _contentStage = new DarkScrollPanel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 8),
                Padding = new Padding(0, 0, 4, 4)
            };

            // ── 视图 1：未登录态 ──────────────────────────────────────────
            _loginView = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Visible = false
            };

            var loginCard = new GoldCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Highlighted = true,
                CornerRadius = 10,
                Padding = new Padding(18, 16, 18, 16),
                Margin = new Padding(0)
            };

            var loginLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            loginLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            loginLayout.Controls.Add(new Label
            {
                Text = "昵称",
                Font = HubTheme.FontBodyBold,
                ForeColor = HubTheme.TextPrimary,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            });

            _txtUsername = new GoldTextBox
            {
                Dock = DockStyle.Top,
                Height = 38,
                Text = _defaultUsername,
                PlaceholderText = "输入你的大盗扎昵称",
                Margin = new Padding(0, 0, 0, 12)
            };
            loginLayout.Controls.Add(_txtUsername);

            loginLayout.Controls.Add(new Label
            {
                Text = "密码",
                Font = HubTheme.FontBodyBold,
                ForeColor = HubTheme.TextPrimary,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            });

            // 暗金边框密码输入行（支持密码遮罩与显示/隐藏切换，AutoSize 列宽防截断）
            var pwdRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 16)
            };
            pwdRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pwdRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            bool pwdFocused = false;
            _pwdBoxWrap = new Panel
            {
                Dock = DockStyle.Fill,
                MinimumSize = new Size(0, 40),
                BackColor = HubTheme.BgInput,
                Margin = new Padding(0, 0, 8, 0)
            };
            _pwdBoxWrap.Paint += (_, e) =>
            {
                using var pen = new Pen(pwdFocused ? HubTheme.Gold : HubTheme.BorderSubtle, 1.2f);
                e.Graphics.DrawRectangle(pen, 0, 0, _pwdBoxWrap.Width - 1, _pwdBoxWrap.Height - 1);
            };

            _txtPassword = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = HubTheme.BgInput,
                ForeColor = HubTheme.TextPrimary,
                Font = HubTheme.FontBody,
                UseSystemPasswordChar = true,
                PlaceholderText = "输入登录密码（请牢记此密码）"
            };
            _txtPassword.GotFocus += (_, _) => { pwdFocused = true; _pwdBoxWrap.Invalidate(); };
            _txtPassword.LostFocus += (_, _) => { pwdFocused = false; _pwdBoxWrap.Invalidate(); };
            _txtPassword.KeyDown += async (_, e) =>
            {
                if (e.KeyCode == Keys.Enter && !_busy)
                {
                    e.SuppressKeyPress = true;
                    await HandleLoginClickAsync();
                }
            };
            _pwdBoxWrap.Click += (_, _) => _txtPassword.Focus();
            _pwdBoxWrap.Resize += (_, _) => LayoutPasswordInner();
            _pwdBoxWrap.DpiChangedAfterParent += (_, _) => LayoutPasswordInner();
            _pwdBoxWrap.Controls.Add(_txtPassword);

            _btnTogglePwd = new GoldButton
            {
                Text = "显示",
                Variant = GoldButtonVariant.SubtleDark,
                AutoSize = true,
                LogicalMinWidth = 74,
                LogicalMinHeight = 40,
                Margin = new Padding(0)
            };
            _btnTogglePwd.Click += (_, _) =>
            {
                _txtPassword.UseSystemPasswordChar = !_txtPassword.UseSystemPasswordChar;
                _btnTogglePwd.Text = _txtPassword.UseSystemPasswordChar ? "显示" : "隐藏";
                _txtPassword.Focus();
            };

            pwdRow.Controls.Add(_pwdBoxWrap, 0, 0);
            pwdRow.Controls.Add(_btnTogglePwd, 1, 0);
            loginLayout.Controls.Add(pwdRow);

            _btnLogin = new GoldButton
            {
                Text = "登录并开启云存档",
                Variant = GoldButtonVariant.PrimaryGold,
                Font = HubTheme.FontSectionTitle,
                Dock = DockStyle.Top,
                Height = 44,
                LogicalMinHeight = 42,
                CornerRadius = 8,
                Margin = new Padding(0, 0, 0, 12)
            };
            _btnLogin.Click += async (_, _) => await HandleLoginClickAsync();
            loginLayout.Controls.Add(_btnLogin);

            var lblLoginHint = new Label
            {
                Text = "没注册过直接输入就会自动创建，电脑和手机登同一个号就能一键同步。",
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.TextSecondary,
                AutoSize = true,
                Margin = new Padding(0)
            };
            HubDpiLayout.BindResponsiveWrap(lblLoginHint, loginLayout);
            loginLayout.Controls.Add(lblLoginHint);

            loginCard.Controls.Add(loginLayout);
            _loginView.Controls.Add(loginCard);

            // ── 视图 2：已登录态 ──────────────────────────────────────────
            _accountView = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.Transparent,
                Visible = false
            };

            var accountStack = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 4,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            accountStack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            accountStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            accountStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            accountStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            accountStack.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            // 顶部账号行 + 轻量操作（刷新状态 / 退出登录：AutoSize 列宽彻底杜绝「刷.../退...」）
            var acctTopRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 10)
            };
            acctTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            acctTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            acctTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _lblAccountTitle = new Label
            {
                Text = "当前账号：-",
                Font = HubTheme.FontSectionTitle,
                ForeColor = HubTheme.GoldLight,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };
            _btnRefresh = new GoldButton
            {
                Text = "刷新状态",
                Variant = GoldButtonVariant.SubtleDark,
                AutoSize = true,
                LogicalMinWidth = 92,
                LogicalMinHeight = 34,
                Margin = new Padding(6, 1, 6, 1)
            };
            _btnRefresh.Click += async (_, _) => await RefreshCloudStatusAsync();

            _btnLogout = new GoldButton
            {
                Text = "退出登录",
                Variant = GoldButtonVariant.SubtleDark,
                AutoSize = true,
                LogicalMinWidth = 92,
                LogicalMinHeight = 34,
                Margin = new Padding(0, 1, 0, 1)
            };
            _btnLogout.Click += (_, _) => HandleLogoutClick();

            acctTopRow.Controls.Add(_lblAccountTitle, 0, 0);
            acctTopRow.Controls.Add(_btnRefresh, 1, 0);
            acctTopRow.Controls.Add(_btnLogout, 2, 0);
            accountStack.Controls.Add(acctTopRow, 0, 0);

            // 云端最新存档摘要卡
            var summaryCard = new GoldCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Highlighted = true,
                CornerRadius = 10,
                Padding = new Padding(16, 12, 16, 12),
                Margin = new Padding(0, 0, 0, 12)
            };
            var summaryLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            summaryLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var summaryHeader = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 6)
            };
            summaryHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            summaryHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            summaryHeader.Controls.Add(new Label
            {
                Text = "云端最新存档",
                Font = HubTheme.FontCardTitle,
                ForeColor = HubTheme.TextPrimary,
                AutoSize = true,
                Anchor = AnchorStyles.Left
            }, 0, 0);

            _pillCloudState = new StatusPill { Height = 24, Margin = new Padding(8, 0, 0, 0) };
            _pillCloudState.SetState(PillTone.Neutral, "读取中...", showDot: true);
            summaryHeader.Controls.Add(_pillCloudState, 1, 0);
            summaryLayout.Controls.Add(summaryHeader);

            _lblLatestTimeDevice = new Label
            {
                Text = "正在查询云端存档...",
                Font = HubTheme.FontBody,
                ForeColor = HubTheme.TextPrimary,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4)
            };
            HubDpiLayout.BindResponsiveWrap(_lblLatestTimeDevice, summaryLayout);
            summaryLayout.Controls.Add(_lblLatestTimeDevice);

            _lblLatestProgress = new Label
            {
                Text = string.Empty,
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.GoldLight,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            HubDpiLayout.BindResponsiveWrap(_lblLatestProgress, summaryLayout);
            summaryLayout.Controls.Add(_lblLatestProgress);

            _lblPreviousSummary = new Label
            {
                Text = "上一版备份：暂无",
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.TextMuted,
                AutoSize = true,
                Margin = new Padding(0)
            };
            HubDpiLayout.BindResponsiveWrap(_lblPreviousSummary, summaryLayout);
            summaryLayout.Controls.Add(_lblPreviousSummary);

            summaryCard.Controls.Add(summaryLayout);
            accountStack.Controls.Add(summaryCard, 0, 1);

            // 自动同步云存档设置卡（极简人话，默认关闭，开启后严格防冲突覆盖）
            var autoSyncCard = new GoldCardPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                CornerRadius = 10,
                Padding = new Padding(16, 8, 16, 8),
                Margin = new Padding(0, 0, 0, 12)
            };
            _chkAutoSyncSwitch = new GoldToggleSwitch { Checked = initialAutoSyncEnabled };
            _chkAutoSyncSwitch.CheckedChanged += (_, _) =>
            {
                if (_suppressAutoSyncToggle) return;
                _onAutoSyncChanged(_chkAutoSyncSwitch.Checked);
                if (_lblStatus is { IsDisposed: false })
                {
                    _lblStatus.Text = _chkAutoSyncSwitch.Checked
                        ? "已开启自动同步：开局前检查云端新档，退出后自动上传（有冲突会先询问）。"
                        : "已关闭自动同步，可随时使用下方按钮手动上传或恢复。";
                    _lblStatus.ForeColor = _chkAutoSyncSwitch.Checked ? HubTheme.StatusGreen : HubTheme.TextSecondary;
                }
            };
            var autoSyncRow = new SettingRowControl(
                "自动同步云存档",
                "开局前自动检查云端新档，退出后自动上传本机进度；有冲突时会先询问，不会悄悄覆盖旧档。",
                _chkAutoSyncSwitch,
                showDivider: false,
                emphasizeTitle: true);
            autoSyncCard.Controls.Add(autoSyncRow);
            accountStack.Controls.Add(autoSyncCard, 0, 2);

            // 3 个大操作按钮（上传到云端 / 从云端恢复 / 恢复上一版）
            var actionsLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 0, 0, 4)
            };
            actionsLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            _btnUpload = new GoldButton
            {
                Text = "⬆️ 上传到云端",
                Variant = GoldButtonVariant.PrimaryGold,
                Font = HubTheme.FontSectionTitle,
                Dock = DockStyle.Top,
                Height = 48,
                LogicalMinHeight = 46,
                CornerRadius = 8,
                Margin = new Padding(0, 0, 0, 10)
            };
            _btnUpload.Click += async (_, _) => await HandleUploadClickAsync();

            var restoreRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            restoreRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
            restoreRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
            restoreRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _btnRestoreLatest = new GoldButton
            {
                Text = "⬇️ 从云端恢复",
                Variant = GoldButtonVariant.OutlineGold,
                Font = HubTheme.FontSectionTitle,
                Dock = DockStyle.Fill,
                LogicalMinHeight = 46,
                CornerRadius = 8,
                Enabled = false,
                Margin = new Padding(0, 0, 6, 0)
            };
            _btnRestoreLatest.Click += async (_, _) => await HandleRestoreClickAsync("latest");

            _btnRestorePrevious = new GoldButton
            {
                Text = "↩️ 恢复上一版",
                Variant = GoldButtonVariant.SubtleDark,
                Font = HubTheme.FontBodyBold,
                Dock = DockStyle.Fill,
                LogicalMinHeight = 46,
                CornerRadius = 8,
                Enabled = false,
                Margin = new Padding(6, 0, 0, 0)
            };
            _btnRestorePrevious.Click += async (_, _) => await HandleRestoreClickAsync("previous");

            restoreRow.Controls.Add(_btnRestoreLatest, 0, 0);
            restoreRow.Controls.Add(_btnRestorePrevious, 1, 0);

            actionsLayout.Controls.Add(_btnUpload);
            actionsLayout.Controls.Add(restoreRow);
            accountStack.Controls.Add(actionsLayout, 0, 3);

            _accountView.Controls.Add(accountStack);

            _contentStage.Controls.Add(_accountView);
            _contentStage.Controls.Add(_loginView);

            // 底部提示与关闭按钮（支持自动折行，绝不截断红字报错）
            _lblStatus = new Label
            {
                Text = "提示：云端存档会使用你的密码在本地加密保护，恢复前也会自动留存本机备份。",
                Font = HubTheme.FontSmall,
                ForeColor = HubTheme.TextSecondary,
                AutoSize = true,
                Padding = new Padding(0, 4, 0, 6),
                Margin = new Padding(0, 0, 0, 4)
            };
            HubDpiLayout.BindResponsiveWrap(_lblStatus, root);

            var footerRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Margin = new Padding(0)
            };
            footerRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footerRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _btnClose = new GoldButton
            {
                Text = "关闭",
                Variant = GoldButtonVariant.SubtleDark,
                AutoSize = true,
                LogicalMinWidth = 100,
                LogicalMinHeight = 38,
                Margin = new Padding(0, 2, 0, 2)
            };
            _btnClose.Click += (_, _) => Close();
            footerRow.Controls.Add(_btnClose, 1, 0);

            root.Controls.Add(headerPanel, 0, 0);
            root.Controls.Add(_contentStage, 0, 1);
            root.Controls.Add(_lblStatus, 0, 2);
            root.Controls.Add(footerRow, 0, 3);
            Controls.Add(root);

            AutoScaleDimensions = HubDpiLayout.BaseDpiDimensions;
            AutoScaleMode = AutoScaleMode.Dpi;
            ResumeLayout(false);
            PerformLayout();

            HubDpiLayout.ApplyClampedBounds(
                this,
                logicalPreferredSize: new Size(600, 596),
                logicalMinSize: new Size(500, 440),
                isClientSize: true);

            HandleCreated += (_, _) => ApplyCloudDialogDpiMetrics();
            Shown += (_, _) => ApplyCloudDialogDpiMetrics();
            DpiChanged += (_, _) =>
            {
                if (!IsDisposed && !Disposing && IsHandleCreated)
                {
                    try { BeginInvoke((Action)ApplyCloudDialogDpiMetrics); } catch { }
                }
            };
            ApplyCloudDialogDpiMetrics();

            Shown += async (_, _) => await InitializeViewAsync();
            FormClosing += (_, _) =>
            {
                try { _dialogCts.Cancel(); } catch { }
            };
        }

        private void LayoutPasswordInner()
        {
            if (_pwdBoxWrap.IsDisposed || _txtPassword.IsDisposed) return;
            int padX = HubTheme.Scale(_pwdBoxWrap, 10);
            int innerH = _txtPassword.PreferredHeight;
            int y = Math.Max(4, (_pwdBoxWrap.ClientSize.Height - innerH) / 2);
            _txtPassword.SetBounds(padX, y, Math.Max(20, _pwdBoxWrap.ClientSize.Width - padX * 2), innerH);
        }

        private void ApplyCloudDialogDpiMetrics()
        {
            if (IsDisposed || Disposing) return;

            float dpi = DeviceDpi > 0 ? DeviceDpi : HubDpiLayout.BaseDpi;
            HubChromeDpiMetrics m = ComputeChromeDpiMetrics(dpi);

            SuspendLayout();
            try
            {
                int userInputH = Math.Max(m.CloudInputHeight, _txtUsername.GetPreferredSize(Size.Empty).Height);
                _txtUsername.MinimumSize = new Size(0, userInputH);
                _txtUsername.Height = userInputH;

                int pwdH = Math.Max(m.CloudInputHeight, _txtPassword.PreferredHeight + HubTheme.Scale(this, 16));
                _pwdBoxWrap.MinimumSize = new Size(0, pwdH);
                _pwdBoxWrap.Height = pwdH;
                LayoutPasswordInner();

                int togglePwdH = Math.Max(pwdH, _btnTogglePwd.GetPreferredSize(Size.Empty).Height);
                _btnTogglePwd.MinimumSize = new Size(0, togglePwdH);

                int loginH = Math.Max(m.CloudLoginBtnHeight, _btnLogin.GetPreferredSize(Size.Empty).Height);
                _btnLogin.MinimumSize = new Size(0, loginH);
                _btnLogin.Height = loginH;

                Size pillPref = _pillCloudState.GetPreferredSize(Size.Empty);
                int cloudPillH = Math.Max(m.CloudPillHeight, pillPref.Height);
                _pillCloudState.Size = new Size(Math.Max(_pillCloudState.Width, pillPref.Width), cloudPillH);

                int uploadH = Math.Max(m.CloudUploadBtnHeight, _btnUpload.GetPreferredSize(Size.Empty).Height);
                _btnUpload.MinimumSize = new Size(0, uploadH);
                _btnUpload.Height = uploadH;

                int restoreH = Math.Max(
                    m.CloudRestoreRowHeight,
                    Math.Max(_btnRestoreLatest.GetPreferredSize(Size.Empty).Height, _btnRestorePrevious.GetPreferredSize(Size.Empty).Height));
                _btnRestoreLatest.MinimumSize = new Size(0, restoreH);
                _btnRestoreLatest.Height = restoreH;
                _btnRestorePrevious.MinimumSize = new Size(0, restoreH);
                _btnRestorePrevious.Height = restoreH;

                int actMinH = Math.Max(m.CloudActionBtnMinHeight, _btnRefresh.GetPreferredSize(Size.Empty).Height);
                _btnRefresh.MinimumSize = new Size(0, actMinH);
                _btnLogout.MinimumSize = new Size(0, actMinH);
                _btnClose.MinimumSize = new Size(0, Math.Max(m.CloudActionBtnMinHeight, _btnClose.GetPreferredSize(Size.Empty).Height));
            }
            finally
            {
                ResumeLayout(true);
            }
        }

        private async Task InitializeViewAsync()
        {
            CloudSaveSession? existing = _service.TryLoadSession();
            if (existing == null)
            {
                SwitchToLoginView(_defaultUsername);
                return;
            }

            SwitchToAccountView(existing.Username);
            await RefreshCloudStatusAsync();
        }

        private void SwitchToLoginView(string? prefillUser, string? statusText = null, Color? statusColor = null)
        {
            _latestSlot = null;
            _previousSlot = null;
            _accountView.Visible = false;
            _loginView.Visible = true;
            _loginView.BringToFront();

            if (!string.IsNullOrWhiteSpace(prefillUser) && string.IsNullOrWhiteSpace(_txtUsername.Text))
            {
                _txtUsername.Text = prefillUser.Trim();
            }
            _txtPassword.Text = string.Empty;

            if (!string.IsNullOrWhiteSpace(statusText))
            {
                _lblStatus.Text = statusText;
                _lblStatus.ForeColor = statusColor ?? HubTheme.TextSecondary;
            }
        }

        private void SwitchToAccountView(string username)
        {
            _loginView.Visible = false;
            _accountView.Visible = true;
            _accountView.BringToFront();
            _lblAccountTitle.Text = $"当前账号：{username}";
        }

        private void SetBusy(bool busy, string? statusText = null, Color? statusColor = null)
        {
            _busy = busy;
            _btnLogin.Enabled = !busy;
            _btnRefresh.Enabled = !busy;
            _btnLogout.Enabled = !busy;
            _chkAutoSyncSwitch.Enabled = !busy;
            _btnUpload.Enabled = !busy;
            _btnRestoreLatest.Enabled = !busy && _latestSlot != null;
            _btnRestorePrevious.Enabled = !busy && _previousSlot != null;
            _btnClose.Enabled = !busy;

            if (!string.IsNullOrWhiteSpace(statusText))
            {
                _lblStatus.Text = statusText;
                _lblStatus.ForeColor = statusColor ?? HubTheme.TextSecondary;
            }
        }

        private void RenderCloudSlots(CloudSaveSlotInfo? latest, CloudSaveSlotInfo? previous)
        {
            _latestSlot = latest;
            _previousSlot = previous;

            CloudSaveSession? session = _service.TryLoadSession();
            bool hasNewerFromOther = latest != null &&
                                     session != null &&
                                     latest.Revision > session.LastSyncedRevision &&
                                     !string.Equals(latest.DeviceLabel, session.DeviceLabel, StringComparison.OrdinalIgnoreCase);

            if (latest == null)
            {
                _pillCloudState.SetState(PillTone.Neutral, "云端暂无存档", showDot: false);
                _lblLatestTimeDevice.Text = "云端还没有你的存档。";
                _lblLatestProgress.Text = "点击下方「上传到云端」即可保存当前电脑的进度。";
                _lblLatestProgress.ForeColor = HubTheme.TextSecondary;
                _onNewerBadgeChanged(false, null);
            }
            else
            {
                _pillCloudState.SetState(
                    hasNewerFromOther ? PillTone.Amber : PillTone.Green,
                    hasNewerFromOther ? "另一台设备有新档" : "云端已存档",
                    showDot: true);
                _lblLatestTimeDevice.Text = $"上传时间：{latest.FormatLocalTime()}   ·   来源：{latest.FormatDeviceDisplay()}";
                _lblLatestProgress.Text = latest.Summary.FormatDisplayLine();
                _lblLatestProgress.ForeColor = HubTheme.GoldLight;

                if (hasNewerFromOther)
                {
                    _onNewerBadgeChanged(true, $"检测到另一台设备（{latest.FormatDeviceDisplay()}）于 {latest.FormatLocalTime()} 上传了新存档。");
                }
                else
                {
                    _onNewerBadgeChanged(false, null);
                }
            }

            if (previous != null)
            {
                _lblPreviousSummary.Text = $"上一版备份：{previous.FormatLocalTime()} · {previous.FormatDeviceDisplay()}（{previous.Summary.FormatDisplayLine()}）";
                _lblPreviousSummary.ForeColor = HubTheme.TextSecondary;
            }
            else
            {
                _lblPreviousSummary.Text = "上一版备份：暂无（覆盖上传时会自动保留旧版，防止误操作）";
                _lblPreviousSummary.ForeColor = HubTheme.TextMuted;
            }

            _btnRestoreLatest.Enabled = !_busy && _latestSlot != null;
            _btnRestorePrevious.Enabled = !_busy && _previousSlot != null;
        }

        private async Task HandleLoginClickAsync()
        {
            if (_busy || IsDisposed) return;

            string username = _txtUsername.Text.Trim();
            string password = _txtPassword.Text;
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            {
                SetBusy(false, "请输入昵称和密码后再登录。", HubTheme.StatusYellow);
                return;
            }

            string? serverBase = _resolveServerBase();
            if (string.IsNullOrWhiteSpace(serverBase))
            {
                SetBusy(false, "当前未连接到线上服务器，请先检查网络或选择线上服务器。", HubTheme.StatusRed);
                return;
            }

            SetBusy(true, "正在登录云存档账号，请稍候...", HubTheme.GoldLight);
            _btnLogin.Text = "登录中...";
            try
            {
                CloudSaveLoginResult res = await _service.LoginAsync(serverBase, username, password, _dialogCts.Token);
                if (IsDisposed) return;

                if (!res.Ok || res.Session == null)
                {
                    SetBusy(false, res.Message, HubTheme.StatusRed);
                    return;
                }

                _txtPassword.Text = string.Empty;
                SwitchToAccountView(res.Session.Username);
                RenderCloudSlots(res.Status?.Latest, res.Status?.Previous);
                SetBusy(false, res.Message, HubTheme.StatusGreen);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!IsDisposed)
                {
                    SetBusy(false, "登录云存档时出现网络波动，请稍后重试。", HubTheme.StatusRed);
                }
            }
            finally
            {
                if (!IsDisposed)
                {
                    _btnLogin.Text = "登录并开启云存档";
                    SetBusy(false);
                }
            }
        }

        private async Task RefreshCloudStatusAsync()
        {
            if (_busy || IsDisposed) return;

            SetBusy(true, "正在刷新云端存档状态...", HubTheme.GoldLight);
            try
            {
                CloudSaveStatusResult status = await _service.GetStatusAsync(_dialogCts.Token);
                if (IsDisposed) return;

                if (status.AuthExpired)
                {
                    string lastUser = _service.TryLoadSession()?.Username ?? _defaultUsername;
                    SwitchToLoginView(lastUser, "登录状态已过期，请重新输入密码登录。", HubTheme.StatusYellow);
                    return;
                }

                if (!status.Ok)
                {
                    SetBusy(false, status.Message, HubTheme.StatusRed);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(status.Username))
                {
                    _lblAccountTitle.Text = $"当前账号：{status.Username}";
                }
                RenderCloudSlots(status.Latest, status.Previous);
                SetBusy(false, status.Latest != null ? "云端存档状态已更新。" : "云端还没有存档，点击上方「上传到云端」即可保存。", HubTheme.TextSecondary);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!IsDisposed)
                {
                    SetBusy(false, "刷新云端状态失败，请检查网络后重试。", HubTheme.StatusRed);
                }
            }
            finally
            {
                if (!IsDisposed)
                {
                    SetBusy(false);
                }
            }
        }

        private void HandleLogoutClick()
        {
            if (_busy || IsDisposed) return;

            DialogResult choice = MessageBox.Show(
                this,
                "退出后仅清除本机保存的云存档登录状态，不会删除你电脑本地或云端的存档。\n\n确认退出当前云存档账号吗？",
                "退出云存档登录",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (choice != DialogResult.Yes || IsDisposed) return;

            string prevUser = _service.TryLoadSession()?.Username ?? _defaultUsername;
            _service.Logout();
            _suppressAutoSyncToggle = true;
            _chkAutoSyncSwitch.Checked = false;
            _suppressAutoSyncToggle = false;
            _onAutoSyncChanged(false);
            _onNewerBadgeChanged(false, null);
            SwitchToLoginView(prevUser, "已退出云存档登录。", HubTheme.TextSecondary);
        }

        private async Task HandleUploadClickAsync()
        {
            if (_busy || IsDisposed) return;

            bool AskConfirm(string title, string body) =>
                MessageBox.Show(this, body, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

            SetBusy(true, "正在加密并上传当前电脑存档到云端，请稍候...", HubTheme.GoldLight);
            _btnUpload.Text = "正在上传...";
            try
            {
                CloudSaveUploadResult res = await _onUploadAsync(_latestSlot, AskConfirm, _dialogCts.Token);
                if (IsDisposed) return;

                if (res.AuthExpired)
                {
                    string lastUser = _service.TryLoadSession()?.Username ?? _defaultUsername;
                    SwitchToLoginView(lastUser, "登录状态已过期，请重新输入密码登录。", HubTheme.StatusYellow);
                    return;
                }

                if (res.Ok)
                {
                    if (res.Latest != null)
                    {
                        RenderCloudSlots(res.Latest, res.Previous ?? _previousSlot);
                    }
                    else
                    {
                        _busy = false;
                        await RefreshCloudStatusAsync();
                    }
                    SetBusy(false, res.Message, HubTheme.StatusGreen);
                    MessageBox.Show(this, res.Message, "上传成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    if (res.IsConflict && res.Latest != null)
                    {
                        RenderCloudSlots(res.Latest, res.Previous ?? _previousSlot);
                    }
                    SetBusy(false, res.Message, res.IsConflict ? HubTheme.StatusYellow : HubTheme.StatusRed);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!IsDisposed)
                {
                    SetBusy(false, "上传云存档失败，请检查网络后重试。", HubTheme.StatusRed);
                }
            }
            finally
            {
                if (!IsDisposed)
                {
                    _btnUpload.Text = "⬆️ 上传到云端";
                    SetBusy(false);
                }
            }
        }

        private async Task HandleRestoreClickAsync(string slot)
        {
            if (_busy || IsDisposed) return;
            bool isPrevious = string.Equals(slot, "previous", StringComparison.OrdinalIgnoreCase);
            CloudSaveSlotInfo? preview = isPrevious ? _previousSlot : _latestSlot;

            bool AskConfirm(string title, string body) =>
                MessageBox.Show(this, body, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

            SetBusy(true, isPrevious ? "正在恢复云端上一版存档，请稍候..." : "正在从云端下载并恢复存档，请稍候...", HubTheme.GoldLight);
            if (isPrevious)
                _btnRestorePrevious.Text = "恢复中...";
            else
                _btnRestoreLatest.Text = "恢复中...";

            try
            {
                var (ok, authExpired, message) = await _onRestoreAsync(slot, preview, AskConfirm, _dialogCts.Token);
                if (IsDisposed) return;

                if (authExpired)
                {
                    string lastUser = _service.TryLoadSession()?.Username ?? _defaultUsername;
                    SwitchToLoginView(lastUser, "登录状态已过期，请重新输入密码登录。", HubTheme.StatusYellow);
                    return;
                }

                SetBusy(false, message, ok ? HubTheme.StatusGreen : HubTheme.StatusRed);
                if (ok)
                {
                    RenderCloudSlots(_latestSlot, _previousSlot);
                    MessageBox.Show(this, message, "云存档恢复成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else if (!string.Equals(message, "已取消恢复。", StringComparison.Ordinal))
                {
                    MessageBox.Show(this, message, "云存档恢复提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                if (!IsDisposed)
                {
                    SetBusy(false, "恢复云存档时出现异常，请稍后重试。", HubTheme.StatusRed);
                }
            }
            finally
            {
                if (!IsDisposed)
                {
                    _btnRestoreLatest.Text = "⬇️ 从云端恢复";
                    _btnRestorePrevious.Text = "↩️ 恢复上一版";
                    SetBusy(false);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _dialogCts.Cancel(); } catch { }
                _dialogCts.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
