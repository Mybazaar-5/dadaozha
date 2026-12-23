using System.Drawing;
using BazaarHub.Models;
using BazaarHub.Services;

namespace BazaarHub.UI;

/// <summary>
/// 首页「启动与换服」在指定 DPI 下的权威像素度量（单一真源：运行时与 --self-test 共用，彻底杜绝 4K 200%/250% 下硬编码像素裁切）。
/// </summary>
public readonly record struct QuickLaunchDpiMetrics(
    int HeroRightColumnWidth,
    int LaunchButtonHeight,
    int SubActionsRowHeight,
    int PillHeight,
    int ProgressBarHeight,
    int ServerCardsHeight,
    int InputControlHeight,
    int GameStatusMinHeight,
    int GameBtnRowHeight,
    int ToggleChipHeight,
    int AutoSyncCloudChipMinWidth,
    int SaveDirLabelHeight,
    int SavePrimaryRowHeight,
    int SaveSecondaryRowHeight);

/// <summary>
/// 页面 1：「启动与换服」（双端 100% 同构 4 栏第 1 栏核心启动台）。
/// 采用 Hero 启动主卡 + 4 节点实时测速卡 + 双列环境与身份配置卡结构，
/// 100% 保留原有游戏定位、选服、防撞号昵称、单机托管启停与启动前同步能力。
/// </summary>
public sealed class QuickLaunchPage : UserControl
{
    public static QuickLaunchDpiMetrics ComputeDpiMetrics(float dpi) => new(
        HeroRightColumnWidth: HubDpiLayout.ScalePx(316, dpi),
        LaunchButtonHeight: HubDpiLayout.ScalePx(56, dpi),
        SubActionsRowHeight: HubDpiLayout.ScalePx(38, dpi),
        PillHeight: HubDpiLayout.ScalePx(26, dpi),
        ProgressBarHeight: HubDpiLayout.ScalePx(22, dpi),
        ServerCardsHeight: HubDpiLayout.ScalePx(126, dpi),
        InputControlHeight: HubDpiLayout.ScalePx(38, dpi),
        GameStatusMinHeight: HubDpiLayout.ScalePx(40, dpi),
        GameBtnRowHeight: HubDpiLayout.ScalePx(38, dpi),
        ToggleChipHeight: HubDpiLayout.ScalePx(36, dpi),
        AutoSyncCloudChipMinWidth: HubDpiLayout.ScalePx(156, dpi),
        SaveDirLabelHeight: HubDpiLayout.ScalePx(26, dpi),
        SavePrimaryRowHeight: HubDpiLayout.ScalePx(44, dpi),
        SaveSecondaryRowHeight: HubDpiLayout.ScalePx(40, dpi));

    private readonly TableLayoutPanel _heroGrid;
    private readonly TableLayoutPanel _cardsGrid;
    private readonly StatusPill _pillHeroMode;
    private readonly StatusPill _pillHeroNet;
    private readonly StatusPill _pillPtrHint;
    private readonly Label _lblHeroTitle;
    private readonly Label _lblActionStatus;
    private readonly GoldProgressBar _progressBar;
    private readonly GoldButton _btnLaunch;
    private readonly GoldButton _btnLocalServerToggle;
    private readonly GoldButton _btnWorkshop;

    private readonly HubPresetConfig _preset = HubPresetRegistry.Current;
    private readonly ServerModeCard? _cardPresetRemote;
    private readonly ServerModeCard _cardLocal;
    private readonly ServerModeCard _cardCustom;
    private readonly ServerModeCard _cardOfficial;
    private readonly GoldButton _btnRefreshPing;
    private readonly Panel _customUrlRow;
    private readonly GoldComboBox _cmbSavedServers;
    private readonly GoldTextBox _txtCustomUrl;

    private readonly StatusPill _pillGameBadge;
    private readonly GoldTextBox _txtGameDir;
    private readonly Label _lblGameStatus;
    private readonly GoldButton _btnAutoLocate;
    private readonly GoldButton _btnBrowseGame;
    private readonly GoldButton _btnOpenGame;
    private readonly GoldButton _btnDecoupleStandalone;
    private readonly GoldButton _btnImportBasePack;
    private readonly GoldButton _btnSwitchOfficial;

    private readonly GoldTextBox _txtPlayerName;
    private readonly GoldToggleChip _chkAutoSync;
    private readonly GoldToggleChip _chkAcceptServerMods;
    private readonly GoldToggleChip _chkBypassSteam;
    private readonly GoldToggleChip _chkUnlockAll;

    private readonly StatusPill _pillSaveBadge;
    private readonly Label _lblSaveDirPath;
    private readonly GoldToggleChip _chkAutoSyncCloudSave;
    private readonly GoldButton _btnCloudSave;
    private readonly GoldButton _btnSaveTransfer;
    private readonly GoldButton _btnExportSave;
    private readonly GoldButton _btnImportSave;
    private readonly GoldButton _btnCheckOnlineUpdate;
    private readonly GoldButton _btnOpenSaveDir;
    private readonly GoldButton _btnCleanResiduals;
    private readonly GoldButton _btnUpdateGuide;
    private readonly ToolTip _cloudSaveToolTip = HubTheme.CreateDarkToolTip();

    private readonly Dictionary<ServerMode, ServerProbeResult> _latestProbes = new();
    private ServerMode _selectedMode;
    private bool _standaloneRunning;
    private bool _suppressSavedServerSelection;
    private bool _rememberedSelfHostedBypassSteam = true;
    private bool _isIsolatedStandalone;
    private bool _suppressBypassSteamRemember;
    private bool _suppressAutoSyncCloudEvent;

    public event Action? AutoLocateRequested;
    public event Action? BrowseGameDirRequested;
    public event Action? OpenGameDirRequested;
    public event Action? DecoupleOrSyncStandaloneRequested;
    public event Action? ImportStandaloneZipRequested;
    public event Action? SwitchToOfficialDirectoryRequested;
    public event Action<ServerMode>? ServerModeChanged;
    public event Action? ProbeRefreshRequested;
    public event Action? SavePlayerAndConfigRequested;
    public event Action? LaunchRequested;
    public event Action? OpenWorkshopRequested;
    public event Action? ToggleLocalServerRequested;
    public event Action? ExportSaveBackupRequested;
    public event Action? ImportSaveBackupRequested;
    public event Action? CloudSaveRequested;
    public event Action<bool>? AutoSyncCloudSaveToggled;
    public event Action? SaveTransferRequested;
    public event Action? CheckOnlineUpdateRequested;
    public event Action? OpenSaveDirRequested;
    public event Action? CleanResidualsRequested;
    public event Action? ShowUpdateGuideRequested;

    public QuickLaunchPage()
    {
        SuspendLayout();
        BackColor = HubTheme.BgWindow;
        Dock = DockStyle.Fill;
        DoubleBuffered = true;

        var scroll = new DarkScrollPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(22, 16, 22, 18)
        };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        HubTheme.EnableDoubleBuffer(root);
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        // ── 1. Hero 核心启动卡 ──────────────────────────────────────────
        var heroCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Highlighted = true,
            UseHeroGradient = true,
            AccentBarColor = HubTheme.Gold,
            Margin = new Padding(0, 0, 0, 14),
            Padding = new Padding(22, 16, 20, 16)
        };

        _heroGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        _heroGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _heroGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 316));
        _heroGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Hero 左侧信息栈
        var heroLeft = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 18, 0)
        };
        heroLeft.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heroLeft.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        heroLeft.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        heroLeft.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        heroLeft.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var pillsFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4)
        };
        _pillHeroMode = new StatusPill { Height = 24, Margin = new Padding(0, 1, 8, 2) };
        string defaultModeLabel = _preset.HasPresetRemote ? _preset.PresetRemoteName : "本地单机离线版";
        HubIconKind defaultModeIcon = _preset.HasPresetRemote ? HubIconKind.ServerCloud : HubIconKind.ServerLocal;
        _pillHeroMode.SetState(PillTone.Gold, defaultModeLabel, showDot: false, icon: defaultModeIcon);

        _pillHeroNet = new StatusPill { Height = 24, Margin = new Padding(0, 1, 8, 2) };
        _pillHeroNet.SetState(PillTone.Neutral, "正在探测节点...", showDot: true);

        _pillPtrHint = new StatusPill { Height = 26, Margin = new Padding(0, 1, 0, 2) };
        _pillPtrHint.SetState(PillTone.Blue, "21.x 独立分轨", showDot: false, icon: HubIconKind.Shield);

        pillsFlow.Controls.Add(_pillHeroMode);
        pillsFlow.Controls.Add(_pillHeroNet);
        pillsFlow.Controls.Add(_pillPtrHint);
        heroLeft.Controls.Add(pillsFlow, 0, 0);

        _lblHeroTitle = new Label
        {
            Text = _preset.HasPresetRemote
                ? $"准备进入大盗扎 · {_preset.PresetRemoteName}"
                : "准备启动本地单机离线版",
            Font = HubTheme.FontHeroTitle,
            ForeColor = HubTheme.TextPrimary,
            Dock = DockStyle.Top,
            AutoSize = true,
            Margin = new Padding(0, 2, 0, 4)
        };
        heroLeft.Controls.Add(_lblHeroTitle, 0, 1);

        _lblActionStatus = new Label
        {
            Text = "选好服务器和昵称后点击右侧按钮即可开始，单机存档会独立保存。",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            Dock = DockStyle.Top,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        HubDpiLayout.BindResponsiveWrap(_lblActionStatus, heroLeft);
        heroLeft.Controls.Add(_lblActionStatus, 0, 2);

        _progressBar = new GoldProgressBar
        {
            Dock = DockStyle.Top,
            Height = 20,
            ShowPercentage = true,
            Value = 0,
            Margin = new Padding(0, 4, 0, 2)
        };
        heroLeft.Controls.Add(_progressBar, 0, 3);

        // Hero 右侧主操作 CTA 与辅助动作行
        var heroRight = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        heroRight.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heroRight.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        heroRight.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _btnLaunch = new GoldButton
        {
            Text = "同步插件并启动游戏",
            Variant = GoldButtonVariant.PrimaryGold,
            Font = HubTheme.FontLargeAction,
            Icon = HubIconKind.Play,
            CornerRadius = 10,
            Dock = DockStyle.Top,
            Height = 56,
            LogicalMinHeight = 52,
            Margin = new Padding(0, 2, 0, 8)
        };
        _btnLaunch.Click += (_, _) => LaunchRequested?.Invoke();
        heroRight.Controls.Add(_btnLaunch, 0, 0);

        var subActions = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        subActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        subActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        subActions.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _btnLocalServerToggle = new GoldButton
        {
            Text = "预启单机服",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.ServerLocal,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 38,
            Margin = new Padding(0, 0, 5, 0)
        };
        _btnLocalServerToggle.Click += (_, _) => ToggleLocalServerRequested?.Invoke();

        _btnWorkshop = new GoldButton
        {
            Text = "创意工坊 Web",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Workshop,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 38,
            Margin = new Padding(5, 0, 0, 0)
        };
        _btnWorkshop.Click += (_, _) => OpenWorkshopRequested?.Invoke();

        subActions.Controls.Add(_btnLocalServerToggle, 0, 0);
        subActions.Controls.Add(_btnWorkshop, 1, 0);
        heroRight.Controls.Add(subActions, 0, 1);

        _heroGrid.Controls.Add(heroLeft, 0, 0);
        _heroGrid.Controls.Add(heroRight, 1, 0);
        heroCard.Controls.Add(_heroGrid);
        root.Controls.Add(heroCard);

        // ── 2. 服务器与运行模式选择卡 ────────────────────────────────────
        var serverCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 14),
            Padding = new Padding(18, 14, 18, 14)
        };

        var serverLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        serverLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var srvHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 10)
        };
        srvHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        srvHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var srvTitleFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        srvTitleFlow.Controls.Add(new Label
        {
            Text = "服务器与运行模式",
            Font = HubTheme.FontSectionTitle,
            ForeColor = HubTheme.TextPrimary,
            AutoSize = true,
            Margin = new Padding(0, 6, 10, 2)
        });
        srvTitleFlow.Controls.Add(new Label
        {
            Text = "点击卡片一键切换节点 · 自动实时探测延迟与健康状态",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextMuted,
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 2)
        });
        srvHeader.Controls.Add(srvTitleFlow, 0, 0);

        _btnRefreshPing = new GoldButton
        {
            Text = "测速刷新",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Refresh,
            AutoSize = true,
            LogicalMinWidth = 108,
            LogicalMinHeight = 34,
            Margin = new Padding(8, 0, 0, 0)
        };
        _btnRefreshPing.Click += (_, _) => ProbeRefreshRequested?.Invoke();
        srvHeader.Controls.Add(_btnRefreshPing, 1, 0);
        serverLayout.Controls.Add(srvHeader);

        int colCount = _preset.HasPresetRemote ? 4 : 3;
        _cardsGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 126,
            ColumnCount = colCount,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        float colWidth = 100f / colCount;
        for (int i = 0; i < colCount; i++)
        {
            _cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, colWidth));
        }

        _cardLocal = new ServerModeCard(ServerMode.LocalStandalone, "本地单机离线版", "127.0.0.1:8080 · 自动托管")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 10, 0)
        };
        _cardCustom = new ServerModeCard(ServerMode.CustomServer, "自定义服务器", "填入好友或自搭私服地址")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 10, 0)
        };
        _cardOfficial = new ServerModeCard(ServerMode.PureOfficial, "纯净官方原版", "关闭所有插件 · Steam 直连原版")
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(0)
        };
        _cardOfficial.SetProbeStatus(HubTheme.StatusBlue, "已关闭插件，可从 Steam 启动原版");

        _cardLocal.Click += (_, _) => SelectServerMode(ServerMode.LocalStandalone, notify: true);
        _cardCustom.Click += (_, _) => SelectServerMode(ServerMode.CustomServer, notify: true);
        _cardOfficial.Click += (_, _) => SelectServerMode(ServerMode.PureOfficial, notify: true);

        int colIdx = 0;
        if (_preset.HasPresetRemote)
        {
            _cardPresetRemote = new ServerModeCard(
                ServerMode.PresetRemote,
                _preset.PresetRemoteName,
                _preset.PresetRemoteSubtitle)
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 10, 0)
            };
            _cardPresetRemote.Click += (_, _) => SelectServerMode(ServerMode.PresetRemote, notify: true);
            _cardsGrid.Controls.Add(_cardPresetRemote, colIdx++, 0);
        }

        _cardsGrid.Controls.Add(_cardLocal, colIdx++, 0);
        _cardsGrid.Controls.Add(_cardCustom, colIdx++, 0);
        _cardsGrid.Controls.Add(_cardOfficial, colIdx, 0);
        serverLayout.Controls.Add(_cardsGrid);

        // 自定义服务器地址折叠行（仅选中自定义服务器时展开）
        _customUrlRow = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Visible = false,
            BackColor = Color.Transparent,
            Padding = new Padding(0, 10, 0, 0),
            Margin = new Padding(0)
        };
        var customGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 4,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        customGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        customGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        customGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        customGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        customGrid.Controls.Add(new Label
        {
            Text = "自定义服地址",
            Font = HubTheme.FontBodyBold,
            ForeColor = HubTheme.GoldLight,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 10, 0)
        }, 0, 0);

        _txtCustomUrl = new GoldTextBox
        {
            Dock = DockStyle.Fill,
            Height = 36,
            Text = "http://127.0.0.1:8080",
            PlaceholderText = "例如：http://127.0.0.1:8080",
            Margin = new Padding(0, 1, 8, 1)
        };
        _txtCustomUrl.TextChanged += (_, _) =>
        {
            _cardCustom.CardSubtitle = string.IsNullOrWhiteSpace(_txtCustomUrl.Text)
                ? "请输入 http:// 服务器地址"
                : _txtCustomUrl.Text.Trim();
        };

        _cmbSavedServers = new GoldComboBox
        {
            Dock = DockStyle.Fill,
            Height = 36,
            Margin = new Padding(0, 1, 8, 1)
        };
        void ApplyPickedSavedServer()
        {
            if (_suppressSavedServerSelection) return;
            if (_cmbSavedServers.SelectedItem is string picked && !string.IsNullOrWhiteSpace(picked))
            {
                _txtCustomUrl.Text = picked;
            }
        }
        _cmbSavedServers.SelectedIndexChanged += (_, _) => ApplyPickedSavedServer();
        _cmbSavedServers.SelectionCommitted += (_, _) => ApplyPickedSavedServer();

        var btnTestCustom = new GoldButton
        {
            Text = "测试连接",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Refresh,
            AutoSize = true,
            LogicalMinWidth = 104,
            LogicalMinHeight = 36,
            Margin = new Padding(0, 1, 0, 1)
        };
        btnTestCustom.Click += (_, _) => ProbeRefreshRequested?.Invoke();

        customGrid.Controls.Add(_txtCustomUrl, 1, 0);
        customGrid.Controls.Add(_cmbSavedServers, 2, 0);
        customGrid.Controls.Add(btnTestCustom, 3, 0);
        _customUrlRow.Controls.Add(customGrid);
        serverLayout.Controls.Add(_customUrlRow);

        serverCard.Controls.Add(serverLayout);
        root.Controls.Add(serverCard);

        // ── 3. 下半区双列配置卡（游戏目录 | 玩家身份与启动项）────────────
        var bottomSplit = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        bottomSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 48));
        bottomSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52));

        // 3A. 左卡：游戏安装目录与环境
        var gameCard = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 7, 0),
            Padding = new Padding(18, 14, 18, 14)
        };
        var gameLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 6,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        gameLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        gameLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        gameLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        gameLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        gameLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        gameLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        gameLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var gameHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4)
        };
        gameHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        gameHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        gameHeader.Controls.Add(new Label
        {
            Text = "游戏安装目录",
            Font = HubTheme.FontSectionTitle,
            ForeColor = HubTheme.TextPrimary,
            AutoSize = true,
            Anchor = AnchorStyles.Left
        }, 0, 0);

        _pillGameBadge = new StatusPill { Height = 22, Margin = new Padding(6, 0, 0, 0) };
        _pillGameBadge.SetState(PillTone.Neutral, "检测中", showDot: true);
        gameHeader.Controls.Add(_pillGameBadge, 1, 0);
        gameLayout.Controls.Add(gameHeader, 0, 0);

        _txtGameDir = new GoldTextBox
        {
            Dock = DockStyle.Top,
            Height = 36,
            ReadOnly = true,
            PlaceholderText = "未检测到 TheBazaar.exe，请探测或手动选择...",
            Margin = new Padding(0, 4, 0, 4)
        };
        gameLayout.Controls.Add(_txtGameDir, 0, 1);

        _lblGameStatus = new Label
        {
            Text = "正在自动扫描 Steam 库与本机目录...",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            Dock = DockStyle.Top,
            AutoSize = true,
            MinimumSize = new Size(0, 38),
            Padding = new Padding(0, 4, 0, 6)
        };
        HubDpiLayout.BindResponsiveWrap(_lblGameStatus, gameLayout);
        gameLayout.Controls.Add(_lblGameStatus, 0, 2);

        var gameBtnRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 4, 0, 0)
        };
        gameBtnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34));
        gameBtnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        gameBtnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        gameBtnRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _btnAutoLocate = new GoldButton
        {
            Text = "自动探测",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Search,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 38,
            Margin = new Padding(0, 1, 6, 1)
        };
        _btnAutoLocate.Click += (_, _) => AutoLocateRequested?.Invoke();

        _btnBrowseGame = new GoldButton
        {
            Text = "选择目录",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Folder,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 38,
            Margin = new Padding(0, 1, 6, 1)
        };
        _btnBrowseGame.Click += (_, _) => BrowseGameDirRequested?.Invoke();

        _btnOpenGame = new GoldButton
        {
            Text = "打开目录",
            Variant = GoldButtonVariant.SubtleDark,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 38,
            Margin = new Padding(0, 1, 0, 1)
        };
        _btnOpenGame.Click += (_, _) => OpenGameDirRequested?.Invoke();

        gameBtnRow.Controls.Add(_btnAutoLocate, 0, 0);
        gameBtnRow.Controls.Add(_btnBrowseGame, 1, 0);
        gameBtnRow.Controls.Add(_btnOpenGame, 2, 0);
        gameLayout.Controls.Add(gameBtnRow, 0, 3);

        var standaloneBtnRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 6, 0, 0)
        };
        standaloneBtnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        standaloneBtnRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        standaloneBtnRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _btnDecoupleStandalone = new GoldButton
        {
            Text = "创建独立客户端",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Shield,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 36,
            Margin = new Padding(0, 1, 6, 1)
        };
        _btnDecoupleStandalone.Click += (_, _) => DecoupleOrSyncStandaloneRequested?.Invoke();

        _btnImportBasePack = new GoldButton
        {
            Text = "导入独立包 (.zip)",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Download,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 36,
            Margin = new Padding(0, 1, 0, 1)
        };
        _btnImportBasePack.Click += (_, _) => ImportStandaloneZipRequested?.Invoke();

        standaloneBtnRow.Controls.Add(_btnDecoupleStandalone, 0, 0);
        standaloneBtnRow.Controls.Add(_btnImportBasePack, 1, 0);
        gameLayout.Controls.Add(standaloneBtnRow, 0, 4);

        _btnSwitchOfficial = new GoldButton
        {
            Text = "切回 Steam 官方目录",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Official,
            Dock = DockStyle.Top,
            LogicalMinHeight = 36,
            Visible = false,
            Margin = new Padding(0, 6, 0, 0)
        };
        _btnSwitchOfficial.Click += (_, _) => SwitchToOfficialDirectoryRequested?.Invoke();
        gameLayout.Controls.Add(_btnSwitchOfficial, 0, 5);
        gameCard.Controls.Add(gameLayout);

        // 3B. 右卡：玩家身份与启动选项
        var playerCard = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(7, 0, 0, 0),
            Padding = new Padding(18, 14, 18, 14)
        };
        var playerLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        playerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        playerLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        playerLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        playerLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var playerHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4)
        };
        playerHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        playerHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        playerHeader.Controls.Add(new Label
        {
            Text = "玩家账号昵称",
            Font = HubTheme.FontSectionTitle,
            ForeColor = HubTheme.TextPrimary,
            AutoSize = true,
            Margin = new Padding(0, 2, 8, 0)
        }, 0, 0);
        playerHeader.Controls.Add(new Label
        {
            Text = "每个昵称对应独立存档",
            Font = HubTheme.FontCaption,
            ForeColor = HubTheme.TextMuted,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            AutoEllipsis = true
        }, 1, 0);
        playerLayout.Controls.Add(playerHeader, 0, 0);

        var nameRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 3, 0, 3)
        };
        nameRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        nameRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        nameRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _txtPlayerName = new GoldTextBox
        {
            Dock = DockStyle.Fill,
            Height = 36,
            PlaceholderText = "输入玩家昵称...",
            Margin = new Padding(0, 1, 6, 1)
        };

        var btnGenName = new GoldButton
        {
            Text = "防撞号昵称",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Sparkle,
            AutoSize = true,
            LogicalMinWidth = 112,
            LogicalMinHeight = 36,
            Margin = new Padding(0, 1, 6, 1)
        };
        btnGenName.Click += (_, _) => _txtPlayerName.Text = LauncherConfigService.GenerateCollisionSafePlayerName();

        var btnSaveCfg = new GoldButton
        {
            Text = "保存配置",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Save,
            AutoSize = true,
            LogicalMinWidth = 96,
            LogicalMinHeight = 36,
            Margin = new Padding(0, 1, 0, 1)
        };
        btnSaveCfg.Click += (_, _) => SavePlayerAndConfigRequested?.Invoke();

        nameRow.Controls.Add(_txtPlayerName, 0, 0);
        nameRow.Controls.Add(btnGenName, 1, 0);
        nameRow.Controls.Add(btnSaveCfg, 2, 0);
        playerLayout.Controls.Add(nameRow, 0, 1);

        // 2×2 现代胶囊开关网格（零白框、零截断）
        var optsGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 2,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 8, 0, 0)
        };
        optsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        optsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        optsGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        optsGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _chkAutoSync = new GoldToggleChip { Text = "启动前同步插件与 Mod", Checked = true, Dock = DockStyle.Fill, Height = 36, Margin = new Padding(0, 2, 5, 4) };
        _chkAcceptServerMods = new GoldToggleChip { Text = "允许接收服务器 Mod", Checked = true, Dock = DockStyle.Fill, Height = 36, Margin = new Padding(5, 2, 0, 4) };
        _chkBypassSteam = new GoldToggleChip { Text = "脱离 Steam 启动依赖", Checked = true, Dock = DockStyle.Fill, Height = 36, Margin = new Padding(0, 4, 5, 2) };
        _chkBypassSteam.CheckedChanged += (_, _) =>
        {
            if (!_suppressBypassSteamRemember && _selectedMode != ServerMode.PureOfficial && _chkBypassSteam.Enabled)
            {
                _rememberedSelfHostedBypassSteam = _chkBypassSteam.Checked;
            }
        };
        _chkUnlockAll = new GoldToggleChip { Text = "解锁全英雄与藏品", Checked = true, Dock = DockStyle.Fill, Height = 36, Margin = new Padding(5, 4, 0, 2) };

        optsGrid.Controls.Add(_chkAutoSync, 0, 0);
        optsGrid.Controls.Add(_chkAcceptServerMods, 1, 0);
        optsGrid.Controls.Add(_chkBypassSteam, 0, 1);
        optsGrid.Controls.Add(_chkUnlockAll, 1, 1);
        playerLayout.Controls.Add(optsGrid, 0, 2);

        playerCard.Controls.Add(playerLayout);

        bottomSplit.Controls.Add(gameCard, 0, 0);
        bottomSplit.Controls.Add(playerCard, 1, 0);
        root.Controls.Add(bottomSplit);

        // ── 4. 独立保档、跨端存档备份与更新维护卡 ──────────────────────
        var saveCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 14, 0, 0),
            Padding = new Padding(18, 12, 18, 14)
        };

        var saveLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        saveLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        saveLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        saveLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        saveLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        saveLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var saveHeaderRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4)
        };
        saveHeaderRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        saveHeaderRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        saveHeaderRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        saveHeaderRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        saveHeaderRow.Controls.Add(new Label
        {
            Text = "存档与在线更新（支持 PC 与手机互通）",
            Font = HubTheme.FontSectionTitle,
            ForeColor = HubTheme.TextPrimary,
            AutoSize = true,
            Anchor = AnchorStyles.Left
        }, 0, 0);

        // 显式按不含 NoPadding 的真实 DrawText 宽与 DPI 动态设定尺寸，彻底杜绝「自动同步云存...」截断
        _chkAutoSyncCloudSave = new GoldToggleChip
        {
            Text = "自动同步云存档",
            Checked = false,
            AutoSize = false,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(8, 0, 8, 0)
        };
        _chkAutoSyncCloudSave.CheckedChanged += (_, _) =>
        {
            if (_suppressAutoSyncCloudEvent) return;
            AutoSyncCloudSaveToggled?.Invoke(_chkAutoSyncCloudSave.Checked);
        };
        _cloudSaveToolTip.SetToolTip(
            _chkAutoSyncCloudSave,
            "开启后，启动游戏前自动检查云端新档，退出游戏后自动上传本机进度；有冲突时会先询问，不会悄悄覆盖旧档。");
        saveHeaderRow.Controls.Add(_chkAutoSyncCloudSave, 1, 0);

        _pillSaveBadge = new StatusPill { Height = 26, Anchor = AnchorStyles.Right, Margin = new Padding(0, 2, 0, 0) };
        _pillSaveBadge.SetState(PillTone.Green, "存档独立保存", showDot: false, icon: HubIconKind.Shield);
        saveHeaderRow.Controls.Add(_pillSaveBadge, 2, 0);
        saveLayout.Controls.Add(saveHeaderRow, 0, 0);

        _lblSaveDirPath = new Label
        {
            Text = "存档目录：正在定位...",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            Dock = DockStyle.Top,
            Height = 26,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Margin = new Padding(0, 2, 0, 6)
        };
        saveLayout.Controls.Add(_lblSaveDirPath, 0, 1);

        // 第一行高频操作：云存档 / 口令传存档 / 导出存档 / 导入存档 / 检查更新（全弹性 AutoSize 行高，4K 200%/250% 零裁切）
        var savePrimaryRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 5,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 6)
        };
        savePrimaryRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22));
        savePrimaryRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22));
        savePrimaryRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 18));
        savePrimaryRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 18));
        savePrimaryRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        savePrimaryRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _btnCloudSave = new GoldButton
        {
            Text = "☁️ 云存档",
            Variant = GoldButtonVariant.PrimaryGold,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 44,
            Margin = new Padding(0, 2, 5, 2)
        };
        _btnCloudSave.Click += (_, _) => CloudSaveRequested?.Invoke();
        _cloudSaveToolTip.SetToolTip(_btnCloudSave, "登录账号后，可在电脑和手机之间一键同步存档。");

        _btnSaveTransfer = new GoldButton
        {
            Text = "口令传存档",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.ServerCloud,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 44,
            Margin = new Padding(2, 2, 5, 2)
        };
        _btnSaveTransfer.Click += (_, _) => SaveTransferRequested?.Invoke();

        _btnExportSave = new GoldButton
        {
            Text = "导出存档",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Download,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 44,
            Margin = new Padding(2, 2, 5, 2)
        };
        _btnExportSave.Click += (_, _) => ExportSaveBackupRequested?.Invoke();

        _btnImportSave = new GoldButton
        {
            Text = "导入存档",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Upload,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 44,
            Margin = new Padding(2, 2, 5, 2)
        };
        _btnImportSave.Click += (_, _) => ImportSaveBackupRequested?.Invoke();

        _btnCheckOnlineUpdate = new GoldButton
        {
            Text = "检查更新",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Sync,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 44,
            Margin = new Padding(2, 2, 0, 2)
        };
        _btnCheckOnlineUpdate.Click += (_, _) => CheckOnlineUpdateRequested?.Invoke();

        savePrimaryRow.Controls.Add(_btnCloudSave, 0, 0);
        savePrimaryRow.Controls.Add(_btnSaveTransfer, 1, 0);
        savePrimaryRow.Controls.Add(_btnExportSave, 2, 0);
        savePrimaryRow.Controls.Add(_btnImportSave, 3, 0);
        savePrimaryRow.Controls.Add(_btnCheckOnlineUpdate, 4, 0);
        saveLayout.Controls.Add(savePrimaryRow, 0, 2);

        // 第二行日常维护：打开存档目录 / 清理更新残留 / 更新与存档说明（全弹性 AutoSize 行高）
        var saveSecondaryRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        saveSecondaryRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
        saveSecondaryRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        saveSecondaryRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        saveSecondaryRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _btnOpenSaveDir = new GoldButton
        {
            Text = "打开存档目录",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Folder,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 40,
            Margin = new Padding(0, 2, 6, 2)
        };
        _btnOpenSaveDir.Click += (_, _) => OpenSaveDirRequested?.Invoke();

        _btnCleanResiduals = new GoldButton
        {
            Text = "清理更新残留",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Refresh,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 40,
            Margin = new Padding(3, 2, 6, 2)
        };
        _btnCleanResiduals.Click += (_, _) => CleanResidualsRequested?.Invoke();

        _btnUpdateGuide = new GoldButton
        {
            Text = "更新与存档说明",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Warning,
            Dock = DockStyle.Fill,
            LogicalMinHeight = 40,
            Margin = new Padding(3, 2, 0, 2)
        };
        _btnUpdateGuide.Click += (_, _) => ShowUpdateGuideRequested?.Invoke();

        saveSecondaryRow.Controls.Add(_btnOpenSaveDir, 0, 0);
        saveSecondaryRow.Controls.Add(_btnCleanResiduals, 1, 0);
        saveSecondaryRow.Controls.Add(_btnUpdateGuide, 2, 0);
        saveLayout.Controls.Add(saveSecondaryRow, 0, 3);

        saveCard.Controls.Add(saveLayout);
        root.Controls.Add(saveCard);

        scroll.Controls.Add(root);
        Controls.Add(scroll);

        AutoScaleDimensions = HubDpiLayout.BaseDpiDimensions;
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(false);
        PerformLayout();

        HandleCreated += (_, _) => ApplyHighDpiMetrics();
        Load += (_, _) => ApplyHighDpiMetrics();
        ApplyHighDpiMetrics();

        SelectServerMode(_preset.DefaultMode, notify: false);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ApplyHighDpiMetrics();
    }

    private void ApplyHighDpiMetrics()
    {
        if (IsDisposed || Disposing) return;

        float dpi = DeviceDpi > 0 ? DeviceDpi : HubDpiLayout.BaseDpi;
        QuickLaunchDpiMetrics m = ComputeDpiMetrics(dpi);

        SuspendLayout();
        try
        {
            // 1. Hero 右侧操作列与按钮行（根治 TableLayoutPanel Absolute 列宽在 4K 200%/250% 下不被 AutoScale 缩放）
            if (_heroGrid.ColumnStyles.Count > 1)
            {
                _heroGrid.ColumnStyles[1].SizeType = SizeType.Absolute;
                _heroGrid.ColumnStyles[1].Width = m.HeroRightColumnWidth;
            }

            int launchH = Math.Max(m.LaunchButtonHeight, _btnLaunch.GetPreferredSize(Size.Empty).Height);
            _btnLaunch.MinimumSize = new Size(0, launchH);
            _btnLaunch.Height = launchH;

            ApplyRowButtonHeight(m.SubActionsRowHeight, _btnLocalServerToggle, _btnWorkshop);

            int progH = Math.Max(m.ProgressBarHeight, HubTheme.FontSmall.Height + HubTheme.Scale(this, 6));
            _progressBar.MinimumSize = new Size(0, progH);
            _progressBar.Height = progH;

            // 2. 服务器模式卡与输入框高度
            _cardsGrid.Height = m.ServerCardsHeight;
            ApplyInputHeight(m.InputControlHeight, _txtCustomUrl, _cmbSavedServers, _txtGameDir, _txtPlayerName);

            _lblGameStatus.MinimumSize = new Size(0, m.GameStatusMinHeight);
            ApplyRowButtonHeight(m.GameBtnRowHeight, _btnAutoLocate, _btnBrowseGame, _btnOpenGame);
            ApplyRowButtonHeight(m.GameBtnRowHeight, _btnDecoupleStandalone, _btnImportBasePack);
            ApplyRowButtonHeight(m.GameBtnRowHeight, _btnSwitchOfficial);

            // 3. 2×2 胶囊开关
            foreach (GoldToggleChip chip in new[] { _chkAutoSync, _chkAcceptServerMods, _chkBypassSteam, _chkUnlockAll })
            {
                int chipH = Math.Max(m.ToggleChipHeight, chip.GetPreferredSize(Size.Empty).Height);
                chip.MinimumSize = new Size(0, chipH);
                chip.Height = chipH;
            }

            // 4. 全页状态胶囊高度统一缩放（含云存档独立保存徽标）
            foreach (StatusPill pill in new[] { _pillHeroMode, _pillHeroNet, _pillPtrHint, _pillGameBadge, _pillSaveBadge })
            {
                Size pref = pill.GetPreferredSize(Size.Empty);
                int pillH = Math.Max(m.PillHeight, pref.Height);
                if (pill.Height != pillH || pill.Width < pref.Width)
                {
                    pill.Size = new Size(Math.Max(pill.Width, pref.Width), pillH);
                }
            }

            // 5. 「自动同步云存档」胶囊：按与 OnPaint 同口径（不含 NoPadding）测宽并留足安全余量，全 DPI 0 截断
            Size autoSyncTextSz = TextRenderer.MeasureText(
                _chkAutoSyncCloudSave.Text,
                _chkAutoSyncCloudSave.Font,
                new Size(2000, 200),
                TextFormatFlags.SingleLine);
            int autoSyncW = Math.Max(
                m.AutoSyncCloudChipMinWidth,
                HubTheme.Scale(this, 9 + 14 + 7 + 18) + autoSyncTextSz.Width);
            int autoSyncH = Math.Max(
                m.ToggleChipHeight,
                Math.Max(_chkAutoSyncCloudSave.GetPreferredSize(Size.Empty).Height, autoSyncTextSz.Height + HubTheme.Scale(this, 12)));
            _chkAutoSyncCloudSave.MinimumSize = new Size(autoSyncW, autoSyncH);
            _chkAutoSyncCloudSave.Size = new Size(autoSyncW, autoSyncH);

            // 6. 存档目录标签与双排操作按钮行（云存档 / 口令传存档 / 导出 / 导入 / 检查更新 / 维护行）
            int dirH = Math.Max(m.SaveDirLabelHeight, _lblSaveDirPath.Font.Height + HubTheme.Scale(this, 8));
            _lblSaveDirPath.MinimumSize = new Size(0, dirH);
            _lblSaveDirPath.Height = dirH;

            ApplyRowButtonHeight(m.SavePrimaryRowHeight, _btnCloudSave, _btnSaveTransfer, _btnExportSave, _btnImportSave, _btnCheckOnlineUpdate);
            ApplyRowButtonHeight(m.SaveSecondaryRowHeight, _btnOpenSaveDir, _btnCleanResiduals, _btnUpdateGuide);
        }
        finally
        {
            ResumeLayout(true);
        }
    }

    private static void ApplyRowButtonHeight(int minScaledHeight, params GoldButton[] buttons)
    {
        int rowH = minScaledHeight;
        foreach (GoldButton btn in buttons)
        {
            if (btn.IsDisposed) continue;
            rowH = Math.Max(rowH, btn.GetPreferredSize(Size.Empty).Height);
        }
        foreach (GoldButton btn in buttons)
        {
            if (btn.IsDisposed) continue;
            btn.MinimumSize = new Size(0, rowH);
            btn.Height = rowH;
        }
    }

    private static void ApplyInputHeight(int minScaledHeight, params Control[] controls)
    {
        foreach (Control ctrl in controls)
        {
            if (ctrl.IsDisposed) continue;
            int h = Math.Max(minScaledHeight, ctrl.GetPreferredSize(Size.Empty).Height);
            ctrl.MinimumSize = new Size(0, h);
            ctrl.Height = h;
        }
    }

    public ServerMode SelectedMode => _selectedMode;
    public string CustomServerUrl => _txtCustomUrl.Text.Trim();
    public string PlayerNameInput => _txtPlayerName.Text.Trim();
    public void SetPlayerNameInput(string playerName) => _txtPlayerName.Text = playerName?.Trim() ?? string.Empty;
    public bool AutoSyncBeforeLaunch => _chkAutoSync.Checked;
    public bool AutoSyncCloudSave => _chkAutoSyncCloudSave.Checked;
    public bool AcceptServerMods => _chkAcceptServerMods.Checked;

    public void SetAutoSyncCloudSaveChecked(bool enabled)
    {
        if (IsDisposed || Disposing || _chkAutoSyncCloudSave.IsDisposed) return;
        _suppressAutoSyncCloudEvent = true;
        try
        {
            _chkAutoSyncCloudSave.Checked = enabled;
        }
        finally
        {
            _suppressAutoSyncCloudEvent = false;
        }
    }
    public bool BypassSteam =>
        StandaloneClientService.ShouldForceBypassSteam(_isIsolatedStandalone, _selectedMode)
            ? true
            : _chkBypassSteam.Checked;
    public bool RememberedSelfHostedBypassSteam =>
        (_selectedMode == ServerMode.PureOfficial || _isIsolatedStandalone)
            ? _rememberedSelfHostedBypassSteam
            : _chkBypassSteam.Checked;
    public bool UnlockEverything => _chkUnlockAll.Checked;

    private void UpdateBypassSteamControlState()
    {
        _suppressBypassSteamRemember = true;
        try
        {
            if (_selectedMode == ServerMode.PureOfficial)
            {
                _chkBypassSteam.Checked = false;
                _chkBypassSteam.Enabled = false;
                _cloudSaveToolTip.SetToolTip(_chkBypassSteam, "纯净官方原版模式会通过 Steam 启动游戏。");
            }
            else if (_isIsolatedStandalone)
            {
                _chkBypassSteam.Checked = true;
                _chkBypassSteam.Enabled = false;
                _cloudSaveToolTip.SetToolTip(_chkBypassSteam, "独立客户端已自动开启免 Steam 启动，无需运行 Steam 即可直接进入游戏。");
            }
            else
            {
                _chkBypassSteam.Enabled = true;
                _chkBypassSteam.Checked = _rememberedSelfHostedBypassSteam;
                _cloudSaveToolTip.SetToolTip(_chkBypassSteam, "开启后无需运行 Steam 客户端即可直接启动游戏。");
            }
        }
        finally
        {
            _suppressBypassSteamRemember = false;
        }
    }

    public void SetGameInstallInfo(GameInstallInfo? info)
    {
        _isIsolatedStandalone = info?.IsIsolatedStandalone == true;
        UpdateBypassSteamControlState();

        if (info == null || string.IsNullOrWhiteSpace(info.GameDirectory))
        {
            _txtGameDir.Text = string.Empty;
            _lblGameStatus.Text = "未检测到游戏目录，请点击「创建独立客户端」、「导入独立包」或「选择目录」。";
            _lblGameStatus.ForeColor = HubTheme.StatusYellow;
            _pillGameBadge.SetState(PillTone.Amber, "未定位", showDot: true);
            _pillPtrHint.SetState(PillTone.Amber, "建议创建独立客户端", showDot: false, icon: HubIconKind.Shield);
            _btnDecoupleStandalone.Text = "创建独立客户端";
            _btnDecoupleStandalone.Variant = GoldButtonVariant.OutlineGold;
            _btnSwitchOfficial.Visible = false;
            return;
        }

        _txtGameDir.Text = info.GameDirectory;
        _btnSwitchOfficial.Visible = info.IsIsolatedStandalone
            || (info.IsValidGameInstall && info.HasNonAsciiPath && !info.IsSteamManagedDirectory);
        _btnSwitchOfficial.Variant = info.HasNonAsciiPath ? GoldButtonVariant.OutlineGold : GoldButtonVariant.SubtleDark;

        if (info.IsValidGameInstall && info.HasNonAsciiPath)
        {
            _lblGameStatus.Text = "当前目录路径包含中文或特殊字符，可能导致无法进游戏，请迁到英文目录或切回 Steam。";
            _lblGameStatus.ForeColor = HubTheme.StatusYellow;
            _pillGameBadge.SetState(PillTone.Amber, "路径含中文", showDot: true);
            _pillPtrHint.SetState(PillTone.Amber, "路径含中文 · 需迁英文目录", showDot: false, icon: HubIconKind.Warning);
            _btnDecoupleStandalone.Text = info.IsIsolatedStandalone ? "一键迁到英文目录" : "创建英文独立端";
            _btnDecoupleStandalone.Variant = GoldButtonVariant.PrimaryGold;
            return;
        }

        _btnDecoupleStandalone.Variant = GoldButtonVariant.OutlineGold;
        _lblGameStatus.Text = $"{info.BuildSummaryText()}（来源：{info.SourceHint}）";

        if (info.IsIsolatedStandalone)
        {
            _pillPtrHint.SetState(PillTone.Green, "独立客户端 · 已隔离更新", showDot: false, icon: HubIconKind.Shield);
            _btnDecoupleStandalone.Text = "同步官方新版本";
        }
        else if (info.IsSteamManagedDirectory)
        {
            _pillPtrHint.SetState(PillTone.Amber, "Steam 目录 · 建议分轨", showDot: false, icon: HubIconKind.Warning);
            _btnDecoupleStandalone.Text = "一键创建独立客户端";
        }
        else
        {
            _pillPtrHint.SetState(PillTone.Blue, "21.x 本地客户端", showDot: false, icon: HubIconKind.Shield);
            _btnDecoupleStandalone.Text = "同步官方新版本";
        }

        if (!info.IsValidGameInstall)
        {
            _lblGameStatus.ForeColor = HubTheme.StatusRed;
            _pillGameBadge.SetState(PillTone.Red, "目录无效", showDot: true);
        }
        else if (info.IsBepInExReady && info.IsPluginOutdated)
        {
            _lblGameStatus.ForeColor = HubTheme.StatusYellow;
            string oldVer = string.IsNullOrWhiteSpace(info.DisplayPluginVersion)
                ? "插件待更新"
                : $"待更新 v{info.DisplayPluginVersion}";
            _pillGameBadge.SetState(PillTone.Amber, oldVer, showDot: true);
        }
        else if (info.IsBepInExReady)
        {
            _lblGameStatus.ForeColor = HubTheme.StatusGreen;
            string ver = string.IsNullOrWhiteSpace(info.DisplayPluginVersion)
                ? "插件就绪"
                : $"插件 v{info.DisplayPluginVersion}";
            _pillGameBadge.SetState(PillTone.Green, ver, showDot: true);
        }
        else
        {
            _lblGameStatus.ForeColor = HubTheme.StatusYellow;
            _pillGameBadge.SetState(PillTone.Amber, "缺少插件", showDot: true);
        }
    }

    public void ApplySnapshotToInputs(LauncherConfigSnapshot snapshot, HubPreferences prefs)
    {
        _txtCustomUrl.Text = string.IsNullOrWhiteSpace(prefs.CustomServerUrl)
            ? LauncherConstants.LocalStandaloneUrl
            : prefs.CustomServerUrl;
        _cardCustom.CardSubtitle = _txtCustomUrl.Text;

        string name = string.IsNullOrWhiteSpace(snapshot.EffectivePlayerName)
            ? LauncherConfigService.GenerateCollisionSafePlayerName()
            : snapshot.EffectivePlayerName;
        _txtPlayerName.Text = name;

        ServerMode inferredMode = snapshot.InferServerMode();
        _rememberedSelfHostedBypassSteam = (inferredMode == ServerMode.PureOfficial || _isIsolatedStandalone)
            ? prefs.RememberedSelfHostedBypassSteam
            : snapshot.BypassSteam;

        _chkAutoSync.Checked = prefs.AutoSyncBeforeLaunch;
        SetAutoSyncCloudSaveChecked(prefs.AutoSyncCloudSave);
        _chkAcceptServerMods.Checked = snapshot.AcceptServerMods;
        _chkUnlockAll.Checked = snapshot.UnlockEverything;

        UpdateSavedServerDropdown(prefs.SavedCustomServers, _txtCustomUrl.Text);
        SelectServerMode(inferredMode, notify: false);
        UpdateBypassSteamControlState();
    }

    public void UpdateSavedServerDropdown(IEnumerable<string>? servers, string? currentUrl)
    {
        static bool ContainsIgnoreCase(GoldComboBox.ItemCollection items, string candidate)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is string existing && string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        _suppressSavedServerSelection = true;
        try
        {
            _cmbSavedServers.Items.Clear();
            if (servers != null)
            {
                foreach (string s in servers)
                {
                    if (!string.IsNullOrWhiteSpace(s) && !ContainsIgnoreCase(_cmbSavedServers.Items, s))
                    {
                        _cmbSavedServers.Items.Add(s);
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(currentUrl) && !ContainsIgnoreCase(_cmbSavedServers.Items, currentUrl))
            {
                _cmbSavedServers.Items.Add(currentUrl);
            }

            int matchedIdx = -1;
            if (!string.IsNullOrWhiteSpace(currentUrl))
            {
                for (int i = 0; i < _cmbSavedServers.Items.Count; i++)
                {
                    if (_cmbSavedServers.Items[i] is string item &&
                        string.Equals(item, currentUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedIdx = i;
                        break;
                    }
                }
            }

            if (matchedIdx >= 0)
            {
                _cmbSavedServers.SelectedIndex = matchedIdx;
            }
            else if (_cmbSavedServers.Items.Count > 0)
            {
                _cmbSavedServers.SelectedIndex = 0;
            }
        }
        finally
        {
            _suppressSavedServerSelection = false;
        }
    }

    public void SelectServerMode(ServerMode mode, bool notify)
    {
        if (mode == ServerMode.PresetRemote && !_preset.HasPresetRemote)
        {
            mode = ServerMode.LocalStandalone;
        }

        // 切入纯净官方原版或独立客户端时记忆普通模式 BypassSteam 偏好，统一交由 UpdateBypassSteamControlState 同步开关状态
        if (mode == ServerMode.PureOfficial && _chkBypassSteam.Enabled)
        {
            _rememberedSelfHostedBypassSteam = _chkBypassSteam.Checked;
        }

        _selectedMode = mode;
        UpdateBypassSteamControlState();
        if (_cardPresetRemote != null)
        {
            _cardPresetRemote.Selected = mode == ServerMode.PresetRemote;
        }
        _cardLocal.Selected = mode == ServerMode.LocalStandalone;
        _cardCustom.Selected = mode == ServerMode.CustomServer;
        _cardOfficial.Selected = mode == ServerMode.PureOfficial;
        _customUrlRow.Visible = mode == ServerMode.CustomServer;

        (string modeLabel, HubIconKind icon, string heroTitle, string launchText) = mode switch
        {
            ServerMode.PresetRemote when _preset.HasPresetRemote => (
                _preset.PresetRemoteName,
                HubIconKind.ServerCloud,
                $"准备进入大盗扎 · {_preset.PresetRemoteName}",
                "同步插件并启动游戏"),
            ServerMode.CustomServer => (
                "自定义服务器",
                HubIconKind.ServerCustom,
                "准备连接自定义自建服务器",
                "同步插件并启动游戏"),
            ServerMode.PureOfficial => (
                "纯净官方原版",
                HubIconKind.Official,
                "准备以纯净官方原版启动",
                "通过 Steam 启动纯净官方原版"),
            _ => (
                "本地单机离线版",
                HubIconKind.ServerLocal,
                "准备启动本地单机离线版",
                "启动本地单机服并进入游戏")
        };

        _pillHeroMode.SetState(mode == ServerMode.PureOfficial ? PillTone.Blue : PillTone.Gold, modeLabel, showDot: false, icon: icon);
        _lblHeroTitle.Text = heroTitle;
        _btnLaunch.Text = launchText;

        if (mode == ServerMode.PureOfficial)
        {
            _lblActionStatus.Text = "已关闭插件，可直接通过 Steam 启动官方原版。";
        }
        else if (notify)
        {
            _lblActionStatus.Text = "已切换为自建服配置，点击右侧按钮即可启动游戏。";
        }
        else if (_lblActionStatus.Text.Contains("已关闭插件", StringComparison.Ordinal))
        {
            _lblActionStatus.Text = "选好服务器和昵称后点击右侧按钮即可开始，单机存档会独立保存。";
        }

        RefreshHeroNetPill();

        if (notify)
        {
            ServerModeChanged?.Invoke(mode);
        }
    }

    public void UpdateServerProbeResult(ServerMode mode, ServerProbeResult result)
    {
        _latestProbes[mode] = result;

        ServerModeCard? card = mode switch
        {
            ServerMode.PresetRemote => _cardPresetRemote,
            ServerMode.LocalStandalone => _cardLocal,
            ServerMode.CustomServer => _cardCustom,
            _ => null
        };

        if (card != null)
        {
            if (!result.IsOnline)
            {
                if (mode == ServerMode.LocalStandalone)
                {
                    card.SetProbeStatus(HubTheme.StatusYellow, "待机中（启动时自动拉起）");
                }
                else
                {
                    card.SetProbeStatus(HubTheme.StatusRed, result.StatusMessage);
                }
            }
            else
            {
                Color lamp = result.LatencyMs <= 120
                    ? HubTheme.StatusGreen
                    : (result.LatencyMs <= 300 ? HubTheme.StatusYellow : HubTheme.StatusRed);
                card.SetProbeStatus(lamp, result.StatusMessage);
            }
        }

        if (mode == _selectedMode)
        {
            RefreshHeroNetPill();
        }
    }

    public void SetStandaloneServerRunning(bool running)
    {
        _standaloneRunning = running;
        if (running)
        {
            _btnLocalServerToggle.Text = "停止单机服";
            _btnLocalServerToggle.Variant = GoldButtonVariant.DangerRed;
            _btnLocalServerToggle.Icon = HubIconKind.Stop;
        }
        else
        {
            _btnLocalServerToggle.Text = "预启单机服";
            _btnLocalServerToggle.Variant = GoldButtonVariant.SubtleDark;
            _btnLocalServerToggle.Icon = HubIconKind.ServerLocal;
        }
    }

    /// <summary>
    /// 同步刷新「本地单机离线版」卡片副标题；发生 8080 端口冲突自动避让时清晰提示目标端口。
    /// </summary>
    public void UpdateLocalStandaloneEndpoint(int activePort, bool fellBackFromDefault)
    {
        _cardLocal.CardSubtitle = fellBackFromDefault && activePort != StandaloneServerHost.DefaultStandalonePort
            ? $"已自动避让 8080 占用 → 127.0.0.1:{activePort}"
            : $"127.0.0.1:{activePort} · 自动托管";
    }

    public void SetProbingState(bool probing)
    {
        _btnRefreshPing.Enabled = !probing;
        _btnRefreshPing.Text = probing ? "测速中..." : "测速刷新";
    }

    public void SetLaunchBusy(bool busy, string statusText, int progressPercent)
    {
        _btnLaunch.Enabled = !busy;
        _lblActionStatus.Text = statusText;
        _progressBar.Value = progressPercent;
    }

    public void SetSaveDirectoryPath(string stateDir, bool hasExistingDb)
    {
        string safeDir = string.IsNullOrWhiteSpace(stateDir) ? "（等待定位）" : stateDir;
        _lblSaveDirPath.Text = $"存档目录：{safeDir}";
        _pillSaveBadge.SetState(
            hasExistingDb ? PillTone.Green : PillTone.Blue,
            hasExistingDb ? "已检测到独立存档" : "独立保档已就绪",
            showDot: false,
            icon: HubIconKind.Shield);
    }

    public void SetSaveBackupBusy(bool busy)
    {
        _btnCloudSave.Enabled = !busy;
        _chkAutoSyncCloudSave.Enabled = !busy;
        _btnSaveTransfer.Enabled = !busy;
        _btnExportSave.Enabled = !busy;
        _btnImportSave.Enabled = !busy;
        _btnCleanResiduals.Enabled = !busy;
    }

    public void SetCloudSaveHasNewerBadge(bool hasNewer, string? tooltip)
    {
        _btnCloudSave.Text = hasNewer ? "云存档 · 有新版" : "☁️ 云存档";
        string tip = !string.IsNullOrWhiteSpace(tooltip)
            ? tooltip.Trim()
            : (hasNewer
                ? "检测到另一台设备上传了新存档，点击可查看并恢复。"
                : "登录账号后，可在电脑和手机之间一键同步存档。");
        _cloudSaveToolTip.SetToolTip(_btnCloudSave, tip);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cloudSaveToolTip.Dispose();
        }
        base.Dispose(disposing);
    }

    public void SetOnlineUpdateBusy(bool busy, string? statusText = null, int? progressPercent = null)
    {
        _btnCheckOnlineUpdate.Enabled = !busy;
        _btnCheckOnlineUpdate.Text = busy ? "检查中..." : "检查更新";
        if (!string.IsNullOrWhiteSpace(statusText))
        {
            _lblActionStatus.Text = statusText;
        }
        if (progressPercent.HasValue)
        {
            _progressBar.Value = Math.Clamp(progressPercent.Value, 0, 100);
        }
    }

    private void RefreshHeroNetPill()
    {
        if (_selectedMode == ServerMode.PureOfficial)
        {
            _pillHeroNet.SetState(PillTone.Blue, "直连官方 Steam 客户端", showDot: true);
            return;
        }

        if (!_latestProbes.TryGetValue(_selectedMode, out ServerProbeResult? probe))
        {
            _pillHeroNet.SetState(PillTone.Neutral, "等待测速...", showDot: true);
            return;
        }

        if (!probe.IsOnline)
        {
            if (_selectedMode == ServerMode.LocalStandalone)
            {
                _pillHeroNet.SetState(
                    _standaloneRunning ? PillTone.Green : PillTone.Amber,
                    _standaloneRunning ? "托管单机服运行中" : "单机服未运行（自动拉起）",
                    showDot: true);
            }
            else
            {
                _pillHeroNet.SetState(PillTone.Red, "节点离线 / 超时", showDot: true);
            }
            return;
        }

        string onlineInfo = probe.OnlinePlayers.HasValue
            ? $"在线 {probe.LatencyMs}ms · {probe.OnlinePlayers.Value} 人"
            : $"节点在线 {probe.LatencyMs}ms";
        PillTone tone = probe.LatencyMs <= 120 ? PillTone.Green : (probe.LatencyMs <= 300 ? PillTone.Amber : PillTone.Red);
        _pillHeroNet.SetState(tone, onlineInfo, showDot: true);
    }
}
