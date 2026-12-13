using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Reflection;
using BazaarHub.Models;
using BazaarHub.Services;

namespace BazaarHub.UI;

/// <summary>
/// 大盗扎自建服启动器主窗体。
/// 采用「暗黑黑曜石 × 暖鎏金」现代桌面架构：DWM 暗黑原生标题栏、精致左侧矢量导航栏、
/// 顶部全局状态条（含醒目 Steam PTR 测试服提示胶囊、实时节点状态与目录状态）以及无闪烁 4 页平滑内容舞台。
/// </summary>
public sealed class MainForm : Form
{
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
    private readonly LauncherConfigService _configService = new();
    private readonly ServerProbeService _probeService = new();
    private readonly UpdateSyncService _syncService = new();
    private readonly PerformanceTunerService _perfService = new();
    private readonly StandaloneServerHost _standaloneHost = new();
    private readonly DiagnosticsExportService _diagService = new();
    private readonly CommunityModClient _communityClient = new();
    private readonly HttpClient _saveBackupHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly ToolTip _toolTip = HubTheme.CreateDarkToolTip();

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
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"大盗扎自建服启动器 · BazaarHub v{LauncherConstants.HubVersion}";
        (_brandIconBitmap, _appWindowIcon) = LoadEmbeddedBrandIcons();
        if (_appWindowIcon != null)
        {
            Icon = _appWindowIcon;
        }
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1060, 680);
        Size = new Size(1240, 780);
        BackColor = HubTheme.BgWindow;
        ForeColor = HubTheme.TextPrimary;
        Font = HubTheme.FontBody;
        DoubleBuffered = true;

        HandleCreated += (_, _) => HubTheme.ApplyDarkWindowChrome(this);

        var mainSplit = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = HubTheme.BgWindow,
            Margin = new Padding(0)
        };
        HubTheme.EnableDoubleBuffer(mainSplit);
        mainSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 236));
        mainSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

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

        var brandPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 86,
            BackColor = HubTheme.BgSidebar
        };
        brandPanel.Paint += PaintBrandHeader;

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

        navContainer.Controls.Add(CreateNavGroupLabel("核心控制台（双端统一 4 栏）"));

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
            Height = 114,
            BackColor = HubTheme.BgSidebar,
            Padding = new Padding(12, 8, 12, 12)
        };
        var footerCard = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            CornerRadius = 10,
            CardBackColor = ColorTranslator.FromHtml("#10141D"),
            CardTopColor = ColorTranslator.FromHtml("#141925"),
            Padding = new Padding(12, 10, 12, 10)
        };

        _lblSidebarMode = new Label
        {
            Text = $"模式：{FormatModeName(_preset.DefaultMode)}",
            Font = HubTheme.FontSmallBold,
            ForeColor = HubTheme.GoldLight,
            BackColor = Color.Transparent,
            Dock = DockStyle.Top,
            Height = 20,
            AutoEllipsis = true
        };
        _lblSidebarGame = new Label
        {
            Text = "游戏：等待检测...",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            BackColor = Color.Transparent,
            Dock = DockStyle.Top,
            Height = 20,
            AutoEllipsis = true
        };
        var lblVersionFooter = new Label
        {
            Text = $"BazaarHub v{LauncherConstants.HubVersion} · 原生零依赖",
            Font = HubTheme.FontCaption,
            ForeColor = HubTheme.TextMuted,
            BackColor = Color.Transparent,
            Dock = DockStyle.Bottom,
            Height = 16
        };
        footerCard.Controls.Add(lblVersionFooter);
        footerCard.Controls.Add(_lblSidebarGame);
        footerCard.Controls.Add(_lblSidebarMode);
        footerWrap.Controls.Add(footerCard);

        // 侧边栏社区与自愿赞助快捷入口（固定位于底部状态卡正上方，全页面常驻可见）
        _qqCopyResetTimer = new System.Windows.Forms.Timer { Interval = 2500 };

        var communityWrap = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 88,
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
        sidebar.Controls.Add(brandPanel);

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
        rightArea.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        rightArea.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // 顶部全局状态条
        var topBar = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = HubTheme.Surface0,
            Padding = new Padding(22, 0, 22, 0),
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
            Dock = DockStyle.Fill,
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
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Padding = new Padding(0, 12, 0, 0),
            Margin = new Padding(0)
        };

        _topPtrPill = new StatusPill
        {
            Height = 27,
            Interactive = true,
            Margin = new Padding(0)
        };
        _topPtrPill.SetState(
            PillTone.Amber,
            "需使用 Steam 官方测试服（PTR 分支）客户端 · 切换说明",
            showDot: false,
            icon: HubIconKind.Warning);
        _topPtrPill.Click += (_, _) => ShowPtrNoticeDialog();
        _toolTip.SetToolTip(
            _topPtrPill,
            "本项目必须配合 Steam 官方测试服（PTR 分支）客户端使用，暂不支持官方正式服最新版。\n在 Steam 库右键《The Bazaar》→ 属性 → 测试版（Betas）中切换至官方测试服（PTR）更新即可。");
        topLeftFlow.Controls.Add(_topPtrPill);

        // 右侧全局状态胶囊组（节点连通灯 + 游戏路径状态 + 版本号）
        var topRightFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Padding = new Padding(8, 12, 0, 0),
            Margin = new Padding(0)
        };

        _topServerPill = new StatusPill { Height = 27, Interactive = true, Margin = new Padding(0, 0, 8, 0) };
        _topServerPill.SetState(PillTone.Neutral, "节点探测中", showDot: true);
        _topServerPill.Click += async (_, _) => await RefreshAllServerProbesAsync();
        _toolTip.SetToolTip(_topServerPill, "点击立即重新探测所有服务器节点延迟与在线状态");

        _topGamePill = new StatusPill { Height = 27, Interactive = true, Margin = new Padding(0, 0, 8, 0) };
        _topGamePill.SetState(PillTone.Neutral, "检测目录中", showDot: true);
        _topGamePill.Click += (_, _) => SelectPage(0);

        _topVersionPill = new StatusPill { Height = 27, Margin = new Padding(0) };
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

        mainSplit.Controls.Add(sidebar, 0, 0);
        mainSplit.Controls.Add(rightArea, 1, 0);
        Controls.Add(mainSplit);

        SelectPage(0);

        Shown += async (_, _) => await InitializeOnStartupAsync();
        FormClosing += OnMainFormClosing;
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
        _diagPage.SetRemoteUploadAvailable(DiagnosticsExportService.ResolvePresetRemoteReportEndpoint(_preset) != null);
    }

    private void ShowPtrNoticeDialog()
    {
        MessageBox.Show(
            this,
            "客户端版本要求（必看）：\n\n" +
            "本自建服与启动器必须配合 Steam 官方测试服（PTR 分支）客户端使用，暂不支持官方正式服最新版。\n\n" +
            "切换步骤：\n" +
            "1. 打开 Steam 游戏库，右键《The Bazaar》；\n" +
            "2. 点击「属性」→ 左侧选择「测试版（Betas）」；\n" +
            "3. 在参与测试版下拉菜单中切换至官方测试服（PTR）并等待更新完成；\n" +
            "4. 回到本启动器确认游戏目录与节点后，一键启动即可。",
            "Steam 官方测试服（PTR 分支）说明",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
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
            AppendLog($"[信息] 大盗扎自建服启动器 BazaarHub v{LauncherConstants.HubVersion} 已就绪（需使用 Steam 官方测试服 PTR 分支客户端）。");
            _preferences = _configService.LoadHubPreferences();
            _perfPage.LoadOptions(_preferences.PerformanceOptions);

            LocateGame(forceFullScan: false);
            RefreshSaveDirectoryDisplay();
            await RefreshAllServerProbesAsync();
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
        string? preferred = forceFullScan ? null : _preferences.LastGameDirectory;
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
        }
    }

    private void SetGameInstall(GameInstallInfo? info)
    {
        _gameInstall = info;
        _launchPage.SetGameInstallInfo(info);

        if (info != null && info.IsValidGameInstall)
        {
            _preferences.LastGameDirectory = info.GameDirectory;
            SavePreferencesQuietly();

            LauncherConfigSnapshot snap = _configService.ReadSnapshot(info.GameDirectory);
            _launchPage.ApplySnapshotToInputs(snap, _preferences);
            SyncLauncherPerfFromCfgIfPresent(info.GameDirectory);
            BackupManifest manifest = _perfService.LoadBackupManifest(info.GameDirectory);
            _perfPage.UpdateBackupBanner(info.GameDirectory, manifest);
            RefreshActivePresetAndSyncToGame(info.GameDirectory);

            AppendLog($"[成功] 已定位游戏目录：{info.GameDirectory}（{info.SourceHint}）");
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
        string customUrl = _launchPage.CustomServerUrl;
        string playerName = _launchPage.PlayerNameInput;
        bool bypassSteam = _launchPage.BypassSteam;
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
                if (mode == ServerMode.CustomServer && string.IsNullOrWhiteSpace(customUrl))
                {
                    LauncherConfigService.SetDoorstopEnabled(gameDir, enabled: true, log: AppendLog);
                    PerformanceTunerService.SyncPreloaderIfAvailable(gameDir, AppendLog);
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

            LauncherConfigSnapshot snap = _configService.ApplyServerAndPlayerSettings(
                _gameInstall.GameDirectory,
                mode,
                customUrl,
                playerName,
                bypassSteam: _launchPage.BypassSteam,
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

        // 等待可能尚未完成的模式切换后台落盘，避免与本次启动前写盘发生文件并发竞态
        await _modePersistLock.WaitAsync(_formCts.Token);
        bool saved;
        try
        {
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
                    _launchPage.SetLaunchBusy(false, "已停用全部自建服插件与 BepInEx 注入，请手动通过 Steam 启动游戏。", 0);
                    MessageBox.Show(this, steamLaunch.Message, "Steam 拉起失败 · 请手动启动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                _launchPage.SetLaunchBusy(false, steamLaunch.Message, 100);
                AppendLog($"[成功] {steamLaunch.Message}");
                return;
            }

            _launchPage.SetLaunchBusy(true, "正在启动《The Bazaar》客户端...", 95);
            RefreshActivePresetAndSyncToGame(gameDir, serverBase);
            Process gameProc = _standaloneHost.LaunchGameAndWatch(
                gameDir,
                perfOptions,
                stopServerOnGameExit: mode == ServerMode.LocalStandalone,
                log: AppendLog);

            string launchOk = mode == ServerMode.LocalStandalone
                ? $"游戏已启动（PID={gameProc.Id}），本地单机服托管运行中，退出游戏后将自动停服。"
                : $"游戏已启动（PID={gameProc.Id}），祝你在大盗扎旗开得胜！";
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
                _diagPage.SetRemoteUploadAvailable(DiagnosticsExportService.ResolvePresetRemoteReportEndpoint(_preset) != null);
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
        _syncPage.SetBusy(true, $"正在下载 {modId} 到本地 BepInEx\\mods\\...", 40);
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
            MessageBox.Show(this, "请先在「快速启动与选服」定位有效的游戏目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        DialogResult confirm = MessageBox.Show(
            this,
            "将从首次原版只读备份（_BazaarHubBackups\\original\\）逐字节恢复所有被调优的原始文件（boot.config、aa\\settings.json、BepInEx.cfg 等），并将自建服总开关 Enabled 设为 false。\n\n确定立即还原纯净官方原版吗？",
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
            Title = "导出排错诊断包 (ZIP)",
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

            MessageBox.Show(this, $"排错诊断包已成功导出至：\n{path}", "导出成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
            AppendLog("[诊断] 正在按需采集精简 PC 诊断包（自动脱敏，≤140 KB）...");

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
                ? $"精简 PC 诊断包已复制到剪贴板（{kb:0.0} KB，已自动脱敏）。"
                : $"已生成精简 PC 诊断包（{kb:0.0} KB，已自动脱敏；剪贴板当前被占用，请从保存路径发送）。";
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                summary += $"\n同步保存路径：\n{savedPath}";
            }

            AppendLog($"[成功] 精简 PC 诊断包生成完成（{kb:0.0} KB，剪贴板={(copied ? "已复制" : "未写入")}）。");
            MessageBox.Show(this, summary, "精简诊断包已就绪", MessageBoxButtons.OK, MessageBoxIcon.Information);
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

    private async Task UploadCompactDiagnosticsBundleAsync()
    {
        if (_isExportingDiagnostics || IsClosingOrDisposed) return;
        // 上报目标严格锁定外置预设云服（hub-presets.json），不发往玩家连接的第三方自建服，也不硬编码私服 IP
        string? uploadTarget = DiagnosticsExportService.ResolvePresetRemoteReportEndpoint(_preset);
        if (string.IsNullOrWhiteSpace(uploadTarget))
        {
            DialogResult fallback = MessageBox.Show(
                this,
                "当前为开源无预设云服模式（未配置 hub-presets.json），已自动切换为本地导出。\n\n是否立即导出本地脱敏排错诊断包（.zip）？",
                "无预设云服节点",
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
            $"即将把自动脱敏后的精简 PC 诊断包（≤140 KB，已剥离全部 Token/密码/本机用户路径）上报至开发者预设云服：\n{uploadTarget}/api/diagnostics/report\n\n是否确认本次手动上报？",
            "确认手动上报诊断包",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes || IsClosingOrDisposed) return;

        bool offerZipFallback = false;
        string fallbackReason = string.Empty;
        _isExportingDiagnostics = true;
        _diagPage.SetExportBusy(true);
        try
        {
            AppendLog($"[诊断] 正在采集本机与活跃服诊断快照，并上报至预设云服 {uploadTarget} ...");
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
                MessageBox.Show(this, message, "诊断包上报成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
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
                $"{fallbackReason}\n\n远端云服当前不可达或处于离线状态，是否改为导出本地排错诊断包（.zip）？",
                "远端上报失败 · 降级本地导出",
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

        // 侧边栏底部摘要
        _lblSidebarMode.Text = $"模式：{modeName}";
        if (_gameInstall?.IsValidGameInstall == true)
        {
            if (_gameInstall.IsBepInExReady && _gameInstall.IsPluginOutdated)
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
                _topGamePill.SetState(PillTone.Amber, "缺 BepInEx 插件", showDot: true);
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
            "PC 端更新与独立保档说明（重要澄清）：\n\n" +
            "1. 本启动器【不内置】整包一键自动下载更新：\n" +
            "   左侧「Mod 与换肤」仅用于在连接服务端时拉取插件 DLL / 汉化 / Mod 资产，不能自动下载新版 PC 压缩包。\n\n" +
            "2. PC 正确升级步骤（不丢档、不堆积旧文件）：\n" +
            "   ① 从 QQ 群 / 夸克网盘 / GitHub Release 手动下载最新 PC 完整压缩包；\n" +
            "   ② 直接解压到一个【全新空目录】，把旧版本整个文件夹删掉即可（不要反复往旧目录里套娃覆盖）。\n\n" +
            "3. 为什么删掉旧目录也不会丢档？\n" +
            $"   PC 单机存档独立存放在：{stateDir}\n" +
            "   与解压目录完全分离！如果您此前使用过老版本（存档在 server\\state 内），首次打开新版会自动无损迁移，原文件不删。\n\n" +
            "4. 跨设备迁移与残留维护：\n" +
            "   - 点击「导出存档」可生成 .bazaarsave.zip（PC ↔ 安卓互通，不含私服地址和登录密钥），可通过 QQ 发给手机或新电脑导入；\n" +
            "   - 导入新存档前会自动为当前旧档创建本地回滚快照；\n" +
            "   - 点击「清理更新残留」可一键清除旧版插件 .bak 备份与中断临时文件，绝不触碰存档、Mod 与原版备份。",
            "PC 更新方式与独立保档说明",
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
                Title = "导出大盗扎跨端存档备份（PC ↔ 安卓互通）",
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

            ServerMode mode = _launchPage.SelectedMode;
            SaveBackupOperationResult result;

            if (mode is ServerMode.PresetRemote or ServerMode.CustomServer)
            {
                string serverBase = ResolveActiveServerBase(mode);
                AppendLog($"[存档导出] 正在从已连接服务端导出跨端通用存档：{serverBase}...");
                result = await SaveBackupService.ExportFromServerAsync(
                    _saveBackupHttp, serverBase, playerName, targetPath, _formCts.Token);
            }
            else if (_standaloneHost.IsManagedServerRunning)
            {
                string localBase = _standaloneHost.ActiveBaseUrl;
                AppendLog($"[存档导出] 本地单机服运行中，正在通过服务端接口导出纯 JSON 跨端存档：{localBase}...");
                result = await SaveBackupService.ExportFromServerAsync(
                    _saveBackupHttp, localBase, playerName, targetPath, _formCts.Token);
            }
            else
            {
                (string? serverDir, string? dataDir) = _standaloneHost.TryResolveBundledServerAndDataDirs();
                string stateDir = StandaloneServerHost.ResolveAndMigrateStateDirectory(serverDir, dataDir, AppendLog);
                RefreshSaveDirectoryDisplay();
                AppendLog($"[存档导出] 正在离线打包独立单机存档目录：{stateDir}...");
                result = SaveBackupService.ExportOfflineStandaloneBackup(
                    stateDir, targetPath, _preferences, playerName, LauncherConstants.HubVersion);
            }

            if (IsClosingOrDisposed) return;

            if (result.Success)
            {
                AppendLog($"[存档导出] 成功：{result.OutputPath}");
                DialogResult openFolder = MessageBox.Show(
                    this,
                    $"{result.Message}\n\n保存位置：\n{result.OutputPath}\n\n（可直接通过 QQ 发送到手机或其他电脑，在安卓启动大厅或另一台 PC 的 BazaarHub 中导入。）\n\n是否立即打开所在文件夹？",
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

    private async Task ImportSaveBackupAsync()
    {
        if (IsClosingOrDisposed || _isBusySaveOperation) return;

        if (UpdateSyncService.IsGameProcessRunning())
        {
            MessageBox.Show(
                this,
                "检测到《The Bazaar》游戏进程（TheBazaar.exe）正在运行。\n\n为防止实时对局与存档覆盖冲突，请先完全关闭游戏后再导入存档。",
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
                ? "跨端 JSON + 单机库"
                : (inspect.HasPortableAccountJson ? "跨端通用 JSON 存档（PC/安卓通用）" : "PC 单机数据库存档");
            string playerDisplay = string.IsNullOrWhiteSpace(inspect.PlayerName) ? "未记录" : inspect.PlayerName;
            string timeDisplay = string.IsNullOrWhiteSpace(inspect.ExportedAtUtc) ? "未知" : inspect.ExportedAtUtc;

            DialogResult confirm = MessageBox.Show(
                this,
                $"已通过安全与完整性校验：\n" +
                $"· 文件名：{Path.GetFileName(zipPath)}\n" +
                $"· 备份类型：{kindText}\n" +
                $"· 导出昵称：{playerDisplay}\n" +
                $"· 导出时间：{timeDisplay}\n\n" +
                "导入前系统将自动为您当前的现有存档留存一份本地安全回滚快照（防止误操作）。\n\n确认立即导入该存档吗？",
                "确认导入存档备份",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (confirm != DialogResult.Yes || IsClosingOrDisposed)
            {
                return;
            }

            string playerName = _launchPage.PlayerNameInput;
            ServerMode mode = _launchPage.SelectedMode;
            SaveBackupOperationResult result;

            if (mode is ServerMode.PresetRemote or ServerMode.CustomServer)
            {
                string serverBase = ResolveActiveServerBase(mode);
                AppendLog($"[存档导入] 正在向服务端提交导入：{serverBase}...");
                result = await SaveBackupService.ImportToServerAsync(
                    _saveBackupHttp, serverBase, playerName, zipPath, cancellationToken: _formCts.Token);
            }
            else
            {
                (string? serverDir, string? dataDir) = _standaloneHost.TryResolveBundledServerAndDataDirs();
                string stateDir = StandaloneServerHost.ResolveAndMigrateStateDirectory(serverDir, dataDir, AppendLog);

                // 若单机服已在运行，或者导入包是跨端纯 JSON（如从安卓/网页端导出），走本地服务端接口安全事务写入
                if (_standaloneHost.IsManagedServerRunning || inspect.HasPortableAccountJson)
                {
                    if (!_standaloneHost.IsManagedServerRunning)
                    {
                        AppendLog("[存档导入] 检测到跨端通用 JSON 存档包，正在自动拉起本地单机服完成安全事务导入...");
                        (bool ready, string startMsg) = await _standaloneHost.EnsureStartedAsync(
                            StandaloneServerHost.DefaultStandalonePort,
                            AppendLog,
                            _formCts.Token,
                            _gameInstall?.GameDirectory);
                        if (IsClosingOrDisposed) return;
                        RefreshStandaloneStatusUi();
                        if (!ready)
                        {
                            MessageBox.Show(this, $"无法启动本地单机服以导入跨端存档：\n{startMsg}", "导入失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            return;
                        }
                    }

                    result = await SaveBackupService.ImportToServerAsync(
                        _saveBackupHttp,
                        _standaloneHost.ActiveBaseUrl,
                        playerName,
                        zipPath,
                        localStateDirForExtraSnapshot: stateDir,
                        cancellationToken: _formCts.Token);
                }
                else
                {
                    AppendLog($"[存档导入] 正在离线原子恢复本地单机存档至：{stateDir}...");
                    result = SaveBackupService.ImportOfflineStandaloneBackup(zipPath, stateDir, log: AppendLog);
                }
            }

            if (IsClosingOrDisposed) return;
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
        if (e.CloseReason == CloseReason.UserClosing && _standaloneHost.IsManagedServerRunning)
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
            _saveBackupHttp.Dispose();
            _modePersistLock.Dispose();
            _formCts.Dispose();
        }
    }
}
