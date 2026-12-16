using System.Drawing;
using BazaarHub.Models;
using BazaarHub.Services;

namespace BazaarHub.UI;

/// <summary>
/// 页面 2：「Mod 与换肤」（双端 100% 同构 4 栏第 2 栏）。
/// 提供插件与汉化词典状态、纯视觉换肤包高亮置顶、本地/服务端 Mod 浏览下载/上传/删除卸载，以及全闪卡快捷开关联动。
/// </summary>
public sealed class UpdateSyncPage : UserControl
{
    private readonly Label _lblPluginVer;
    private readonly Label _lblL10nVer;
    private readonly Label _lblModSummary;
    private readonly Label _lblSyncSummary;
    private readonly GoldProgressBar _progressBar;
    private readonly GoldButton _btnSyncNow;
    private readonly GoldButton _btnCheckOnly;
    private readonly DataGridView _gridFiles;
    private readonly DataGridView _gridMods;
    private readonly Label _lblFilesEmpty;
    private readonly Label _lblModsEmpty;
    private readonly GoldToggleChip _chkUnlockAllFoil;
    private readonly GoldToggleChip _chkAutoEquipFoil;
    private readonly Label _lblFoilStatus;
    private bool _suppressFoilToggleEvents;

    public event Action<bool>? SyncRequested; // true = 下载同步, false = 仅检查
    public event Action? OpenModCacheRequested;
    public event Action? OpenWorkshopRequested;
    public event Action? CleanResidualsRequested;
    public event Action? ShowUpdateGuideRequested;
    public event Action? RefreshCommunityModsRequested;
    public event Action<string>? DownloadCommunityModRequested;
    public event Action<string>? DeleteCommunityModRequested;
    public event Action? UploadLocalModRequested;
    public event Action<bool, bool>? FoilSkinsToggleRequested;

    public UpdateSyncPage()
    {
        SuspendLayout();
        BackColor = HubTheme.BgWindow;
        Dock = DockStyle.Fill;
        DoubleBuffered = true;
        Padding = new Padding(22, 16, 22, 16);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        HubTheme.EnableDoubleBuffer(root);
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 统一顶部标题条
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 三张版本对比卡
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 全闪卡快捷开关与联动条
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 操作栏与进度条
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 42));    // 同步文件明细
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 58));    // 服务器与本地 Mod 列表（纯视觉换肤高亮）

        // ── 1. 顶部标题条（零硬编码坐标）─────────────────────────────────
        var btnUpdateGuide = new GoldButton
        {
            Text = "更新说明",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Warning,
            AutoSize = true,
            LogicalMinWidth = 104,
            LogicalMinHeight = 34,
            Margin = new Padding(0, 0, 8, 2)
        };
        btnUpdateGuide.Click += (_, _) => ShowUpdateGuideRequested?.Invoke();

        var btnClean = new GoldButton
        {
            Text = "清理更新残留",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Refresh,
            AutoSize = true,
            LogicalMinWidth = 120,
            LogicalMinHeight = 34,
            Margin = new Padding(0, 0, 8, 2)
        };
        btnClean.Click += (_, _) => CleanResidualsRequested?.Invoke();

        var btnWorkshop = new GoldButton
        {
            Text = "创意工坊编辑器 (Web)",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Workshop,
            AutoSize = true,
            LogicalMinWidth = 168,
            LogicalMinHeight = 34,
            Margin = new Padding(0, 0, 0, 2)
        };
        btnWorkshop.Click += (_, _) => OpenWorkshopRequested?.Invoke();

        var header = new SectionHeaderBar(
            "Mod 与换肤",
            "管理换肤与玩法 Mod、同步插件资源及开关全部闪卡。",
            btnUpdateGuide, btnClean, btnWorkshop);
        root.Controls.Add(header, 0, 0);

        // ── 2. 三张版本对比统计卡 ────────────────────────────────────────
        var statsGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 96,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 10)
        };
        statsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        statsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        statsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));

        (GoldCardPanel c1, _lblPluginVer) = CreateMetricCard(
            "服务端插件版本", "待检查", "游戏核心插件", HubTheme.Gold);
        c1.Margin = new Padding(0, 0, 10, 0);

        (GoldCardPanel c2, _lblL10nVer) = CreateMetricCard(
            "优化汉化版本", "待检查", "中文翻译词典", HubTheme.StatusBlue);
        c2.Margin = new Padding(0, 0, 10, 0);

        (GoldCardPanel c3, _lblModSummary) = CreateMetricCard(
            "已启用 Mod 与贴图", "待检查", "Mod 与外观资源", HubTheme.StatusGreen);
        c3.Margin = new Padding(0);

        statsGrid.Controls.Add(c1, 0, 0);
        statsGrid.Controls.Add(c2, 1, 0);
        statsGrid.Controls.Add(c3, 2, 0);
        root.Controls.Add(statsGrid, 0, 1);

        // ── 2.5 全闪卡快捷联动条（1,241 张 · 默认关，与局内 ESC → 设置 → 大盗扎同源） ──
        var foilCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            AccentBarColor = HubTheme.Gold,
            Padding = new Padding(16, 8, 14, 8),
            Margin = new Padding(0, 0, 0, 8)
        };
        var foilFlow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        foilFlow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foilFlow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foilFlow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _chkUnlockAllFoil = new GoldToggleChip
        {
            Text = "解锁全部闪卡",
            Checked = false,
            AutoSize = true,
            Margin = new Padding(0, 2, 12, 2)
        };
        _chkAutoEquipFoil = new GoldToggleChip
        {
            Text = "自动装备已解锁闪卡",
            Checked = false,
            AutoSize = true,
            Margin = new Padding(0, 2, 12, 2)
        };
        _chkUnlockAllFoil.CheckedChanged += (_, _) =>
        {
            if (_suppressFoilToggleEvents) return;
            if (!_chkUnlockAllFoil.Checked && _chkAutoEquipFoil.Checked)
            {
                _suppressFoilToggleEvents = true;
                _chkAutoEquipFoil.Checked = false;
                _suppressFoilToggleEvents = false;
            }
            FoilSkinsToggleRequested?.Invoke(_chkUnlockAllFoil.Checked, _chkAutoEquipFoil.Checked);
        };
        _chkAutoEquipFoil.CheckedChanged += (_, _) =>
        {
            if (_suppressFoilToggleEvents) return;
            if (_chkAutoEquipFoil.Checked && !_chkUnlockAllFoil.Checked)
            {
                _suppressFoilToggleEvents = true;
                _chkUnlockAllFoil.Checked = true;
                _suppressFoilToggleEvents = false;
            }
            FoilSkinsToggleRequested?.Invoke(_chkUnlockAllFoil.Checked, _chkAutoEquipFoil.Checked);
        };

        _lblFoilStatus = new Label
        {
            Text = "开关与游戏内「ESC → 设置 → 大盗扎」实时同步",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        foilFlow.Controls.Add(_chkUnlockAllFoil, 0, 0);
        foilFlow.Controls.Add(_chkAutoEquipFoil, 1, 0);
        foilFlow.Controls.Add(_lblFoilStatus, 2, 0);
        foilCard.Controls.Add(foilFlow);
        root.Controls.Add(foilCard, 0, 2);

        // ── 3. 同步操作与进度面板卡 ──────────────────────────────────────
        var toolbarCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 10)
        };
        var barLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 5,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        barLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        barLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        barLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        barLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        barLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 168));

        _btnSyncNow = new GoldButton
        {
            Text = "同步插件与 Mod",
            Variant = GoldButtonVariant.PrimaryGold,
            Icon = HubIconKind.Sync,
            AutoSize = true,
            LogicalMinWidth = 140,
            LogicalMinHeight = 36,
            Margin = new Padding(0, 1, 8, 1)
        };
        _btnSyncNow.Click += (_, _) => SyncRequested?.Invoke(true);

        _btnCheckOnly = new GoldButton
        {
            Text = "仅检查差异",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Search,
            AutoSize = true,
            LogicalMinWidth = 114,
            LogicalMinHeight = 36,
            Margin = new Padding(0, 1, 8, 1)
        };
        _btnCheckOnly.Click += (_, _) => SyncRequested?.Invoke(false);

        var btnOpenCache = new GoldButton
        {
            Text = "打开 Mod 缓存",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Folder,
            AutoSize = true,
            LogicalMinWidth = 128,
            LogicalMinHeight = 36,
            Margin = new Padding(0, 1, 12, 1)
        };
        btnOpenCache.Click += (_, _) => OpenModCacheRequested?.Invoke();

        _lblSyncSummary = new Label
        {
            Text = "同步当前服务器的插件与 Mod 资源。",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };

        _progressBar = new GoldProgressBar
        {
            Dock = DockStyle.Fill,
            ShowPercentage = true,
            Value = 0,
            Margin = new Padding(8, 8, 0, 8)
        };

        barLayout.Controls.Add(_btnSyncNow, 0, 0);
        barLayout.Controls.Add(_btnCheckOnly, 1, 0);
        barLayout.Controls.Add(btnOpenCache, 2, 0);
        barLayout.Controls.Add(_lblSyncSummary, 3, 0);
        barLayout.Controls.Add(_progressBar, 4, 0);
        toolbarCard.Controls.Add(barLayout);
        root.Controls.Add(toolbarCard, 0, 3);

        // ── 4. 文件增量同步明细表 ────────────────────────────────────────
        var filesCard = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 12, 14, 12),
            Margin = new Padding(0, 0, 0, 10)
        };
        var filesTop = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 28,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 6)
        };
        filesTop.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        filesTop.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filesTop.Controls.Add(new Label
        {
            Text = "同步文件明细",
            Font = HubTheme.FontSectionTitle,
            ForeColor = HubTheme.TextPrimary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);

        var filesTableHost = new Panel { Dock = DockStyle.Fill, BackColor = HubTheme.BgInput, Padding = new Padding(1) };
        filesTableHost.Paint += (_, e) =>
        {
            using var pen = new Pen(HubTheme.BorderHairline, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, filesTableHost.Width - 1, filesTableHost.Height - 1);
        };

        _gridFiles = new DataGridView { Dock = DockStyle.Fill };
        HubTheme.StyleDataGridView(_gridFiles);
        _gridFiles.Columns.Add("Category", "类别");
        _gridFiles.Columns.Add("Name", "项目名称");
        _gridFiles.Columns.Add("Target", "本地落盘路径");
        _gridFiles.Columns.Add("Hash", "远端 SHA-256");
        _gridFiles.Columns.Add("Action", "状态");
        _gridFiles.Columns.Add("Detail", "详情");
        _gridFiles.Columns[0].FillWeight = 11;
        _gridFiles.Columns[1].FillWeight = 22;
        _gridFiles.Columns[2].FillWeight = 28;
        _gridFiles.Columns[3].FillWeight = 13;
        _gridFiles.Columns[4].FillWeight = 10;
        _gridFiles.Columns[5].FillWeight = 16;

        _lblFilesEmpty = new Label
        {
            Text = "尚未检查插件与 Mod 同步清单 · 点击上方「同步插件与 Mod」连接当前服务端比对",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextMuted,
            BackColor = HubTheme.BgInput,
            TextAlign = ContentAlignment.MiddleCenter,
            Dock = DockStyle.Fill
        };

        filesTableHost.Controls.Add(_lblFilesEmpty);
        filesTableHost.Controls.Add(_gridFiles);
        _lblFilesEmpty.BringToFront();

        filesCard.Controls.Add(filesTableHost);
        filesCard.Controls.Add(filesTop);
        root.Controls.Add(filesCard, 0, 4);

        // ── 5. 服务器与社区 Mod 列表 ──────────────────────────────────────
        var modsCard = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 12, 14, 12),
            Margin = new Padding(0)
        };

        // 使用 TableLayoutPanel 彻底杜绝按钮负坐标重叠
        var modsTopBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 6)
        };
        modsTopBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        modsTopBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        modsTopBar.Controls.Add(new Label
        {
            Text = "Mod 与纯视觉换肤列表",
            Font = HubTheme.FontSectionTitle,
            ForeColor = HubTheme.TextPrimary,
            AutoSize = true,
            Anchor = AnchorStyles.Left
        }, 0, 0);

        var modsBtnFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            BackColor = Color.Transparent,
            Margin = new Padding(8, 1, 0, 1)
        };

        var btnRefreshCommunity = new GoldButton
        {
            Text = "刷新列表",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Refresh,
            AutoSize = true,
            LogicalMinWidth = 100,
            LogicalMinHeight = 32,
            Margin = new Padding(0, 0, 6, 2)
        };
        btnRefreshCommunity.Click += (_, _) => RefreshCommunityModsRequested?.Invoke();

        var btnDownloadMod = new GoldButton
        {
            Text = "下载选中 Mod",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Download,
            AutoSize = true,
            LogicalMinWidth = 124,
            LogicalMinHeight = 32,
            Margin = new Padding(0, 0, 6, 2)
        };
        btnDownloadMod.Click += (_, _) =>
        {
            if (_gridMods is null) return;
            DataGridViewRow? row = _gridMods.SelectedRows.Count > 0 ? _gridMods.SelectedRows[0] : _gridMods.CurrentRow;
            string? modId = row?.Cells[0].Value?.ToString();
            if (string.IsNullOrWhiteSpace(modId))
            {
                MessageBox.Show(this, "请先在下方列表中点选一个要下载的 Mod。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DownloadCommunityModRequested?.Invoke(modId);
        };

        var btnUploadMod = new GoldButton
        {
            Text = "上传本地 Mod",
            Variant = GoldButtonVariant.PrimaryGold,
            Icon = HubIconKind.Upload,
            AutoSize = true,
            LogicalMinWidth = 118,
            LogicalMinHeight = 32,
            Margin = new Padding(0, 0, 6, 2)
        };
        btnUploadMod.Click += (_, _) => UploadLocalModRequested?.Invoke();

        var btnDeleteMod = new GoldButton
        {
            Text = "删除卸载 Mod",
            Variant = GoldButtonVariant.DangerRed,
            AutoSize = true,
            LogicalMinWidth = 110,
            LogicalMinHeight = 32,
            Margin = new Padding(0, 0, 0, 2)
        };
        btnDeleteMod.Click += (_, _) =>
        {
            if (_gridMods is null) return;
            DataGridViewRow? row = _gridMods.SelectedRows.Count > 0 ? _gridMods.SelectedRows[0] : _gridMods.CurrentRow;
            string? modId = row?.Cells[0].Value?.ToString();
            string? modName = row?.Cells[1].Value?.ToString();
            if (string.IsNullOrWhiteSpace(modId))
            {
                MessageBox.Show(this, "请先在下方列表中点选一个要删除卸载的 Mod。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DialogResult confirm = MessageBox.Show(
                this,
                $"确定要删除 Mod「{modName ?? modId}」吗？\n\n将清理本地文件与缓存；如果连接的是个人服务器，也会同步删除。",
                "确认删除卸载 Mod",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (confirm == DialogResult.Yes)
            {
                DeleteCommunityModRequested?.Invoke(modId);
            }
        };

        modsBtnFlow.Controls.Add(btnRefreshCommunity);
        modsBtnFlow.Controls.Add(btnDownloadMod);
        modsBtnFlow.Controls.Add(btnUploadMod);
        modsBtnFlow.Controls.Add(btnDeleteMod);
        modsTopBar.Controls.Add(modsBtnFlow, 1, 0);

        var modsTableHost = new Panel { Dock = DockStyle.Fill, BackColor = HubTheme.BgInput, Padding = new Padding(1) };
        modsTableHost.Paint += (_, e) =>
        {
            using var pen = new Pen(HubTheme.BorderHairline, 1f);
            e.Graphics.DrawRectangle(pen, 0, 0, modsTableHost.Width - 1, modsTableHost.Height - 1);
        };

        _gridMods = new DataGridView { Dock = DockStyle.Fill };
        HubTheme.StyleDataGridView(_gridMods);
        _gridMods.Columns.Add("Id", "Mod ID");
        _gridMods.Columns.Add("Name", "名称");
        _gridMods.Columns.Add("Version", "版本");
        _gridMods.Columns.Add("Scope", "来源 / 作者");
        _gridMods.Columns.Add("Assets", "内容 / 下载");
        _gridMods.Columns.Add("Desc", "说明");
        _gridMods.Columns[0].FillWeight = 17;
        _gridMods.Columns[1].FillWeight = 20;
        _gridMods.Columns[2].FillWeight = 9;
        _gridMods.Columns[3].FillWeight = 17;
        _gridMods.Columns[4].FillWeight = 15;
        _gridMods.Columns[5].FillWeight = 22;

        _lblModsEmpty = new Label
        {
            Text = "暂无 Mod 记录 · 可点击右上角「刷新列表」拉取服务器与社区 Mod，或上传你的本地作品",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextMuted,
            BackColor = HubTheme.BgInput,
            TextAlign = ContentAlignment.MiddleCenter,
            Dock = DockStyle.Fill
        };

        modsTableHost.Controls.Add(_lblModsEmpty);
        modsTableHost.Controls.Add(_gridMods);
        _lblModsEmpty.BringToFront();

        modsCard.Controls.Add(modsTableHost);
        modsCard.Controls.Add(modsTopBar);
        root.Controls.Add(modsCard, 0, 5);

        Controls.Add(root);

        AutoScaleDimensions = HubDpiLayout.BaseDpiDimensions;
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(false);
        PerformLayout();
    }

    public void UpdateFoilSkinsState(HubFoilSkinsState? state, string? statusText = null)
    {
        if (IsDisposed || Disposing) return;
        _suppressFoilToggleEvents = true;
        try
        {
            if (state != null)
            {
                _chkUnlockAllFoil.Checked = state.UnlockAllFoilCardSkins;
                _chkAutoEquipFoil.Checked = state.AutoEquipAllFoilSkins;
                int total = state.TotalFoilCardSkins > 0 ? state.TotalFoilCardSkins : 1241;
                string ownedInfo = $"已拥有 {state.OwnedFoilCardSkins}/{total} 张";
                _lblFoilStatus.Text = string.IsNullOrWhiteSpace(statusText)
                    ? $"{ownedInfo} · 局内可在 ESC → 设置 → 大盗扎同步切换"
                    : $"{statusText}（{ownedInfo}）";
                _lblFoilStatus.ForeColor = state.UnlockAllFoilCardSkins ? HubTheme.GoldLight : HubTheme.TextSecondary;
            }
            else if (!string.IsNullOrWhiteSpace(statusText))
            {
                _lblFoilStatus.Text = statusText;
                _lblFoilStatus.ForeColor = HubTheme.TextMuted;
            }
        }
        finally
        {
            _suppressFoilToggleEvents = false;
        }
    }

    public void SetBusy(bool busy, string message, int percent)
    {
        _btnSyncNow.Enabled = !busy;
        _btnCheckOnly.Enabled = !busy;
        _lblSyncSummary.Text = message;
        _lblSyncSummary.ForeColor = busy ? HubTheme.GoldLight : HubTheme.TextSecondary;
        _progressBar.Value = percent;
    }

    public void RenderReport(UpdateSyncReport report)
    {
        string pluginVer = !string.IsNullOrWhiteSpace(report.ClientManifest?.LauncherVersion)
            ? $"v{SemVerComparer.FormatDisplayVersion(report.ClientManifest.LauncherVersion)}"
            : (report.DegradedOffline ? "离线缓存" : "服务端未发布");
        _lblPluginVer.Text = pluginVer;

        string l10nVer = !string.IsNullOrWhiteSpace(report.LocalizationRevision)
            ? report.LocalizationRevision
            : (report.DegradedOffline ? "离线缓存" : "服务端未发布");
        _lblL10nVer.Text = l10nVer;

        int modCount = report.ModsManifest?.Mods.Count ?? 0;
        int assetCount = report.ModsManifest?.TotalAssetCount ?? 0;
        _lblModSummary.Text = report.ModsManifest != null
            ? $"{modCount} 个 Mod · {assetCount} 张资产"
            : (report.DegradedOffline ? "离线缓存" : "0 个 Mod");

        string summaryText = report.SummaryMessage;
        if (report.HubUpgradeRecommended && !string.IsNullOrWhiteSpace(report.RecommendedHubVersion))
        {
            string prefix = report.HubUpgradeRequired ? "【需升级启动器】" : "【发现新版 Hub】";
            summaryText = $"{prefix}建议升级至 BazaarHub v{report.RecommendedHubVersion} ｜ {summaryText}";
        }
        _lblSyncSummary.Text = summaryText;
        _lblSyncSummary.ForeColor = report.DegradedOffline || report.HubUpgradeRequired
            ? HubTheme.StatusYellow
            : (report.Success ? HubTheme.StatusGreen : HubTheme.StatusRed);
        _progressBar.Value = 100;

        _gridFiles.Rows.Clear();
        foreach (SyncItemStatus item in report.Items)
        {
            string shortSha = item.RemoteSha256.Length >= 10 ? item.RemoteSha256[..10] : item.RemoteSha256;
            int idx = _gridFiles.Rows.Add(
                item.Category,
                item.DisplayName,
                item.TargetRelativePath,
                shortSha,
                item.Action,
                item.Detail);

            Color actionColor = item.Action switch
            {
                "已更新" or "已是最新" or "已保留" => HubTheme.StatusGreen,
                "已保护" => HubTheme.StatusBlue,
                "已回滚" => HubTheme.StatusYellow,
                "待更新" or "待下载" => HubTheme.GoldLight,
                "失败" or "已拦截" => HubTheme.StatusRed,
                _ => HubTheme.TextPrimary
            };
            _gridFiles.Rows[idx].Cells[4].Style.ForeColor = actionColor;
            _gridFiles.Rows[idx].Cells[4].Style.SelectionForeColor = actionColor;
            _gridFiles.Rows[idx].Cells[4].Style.Font = HubTheme.FontBodyBold;
        }
        _gridFiles.ClearSelection();
        _lblFilesEmpty.Visible = _gridFiles.Rows.Count == 0;

        if (report.ModsManifest != null && report.ModsManifest.Mods.Count > 0)
        {
            _gridMods.Rows.Clear();
            foreach (RemoteModEntry mod in report.ModsManifest.Mods)
            {
                int modAssets = mod.Assets.Count > 0
                    ? mod.Assets.Count
                    : report.ModsManifest.Assets.Count(a => string.Equals(a.ModId, mod.Id, StringComparison.OrdinalIgnoreCase));

                _gridMods.Rows.Add(
                    mod.Id,
                    mod.Name,
                    mod.Version,
                    $"全服启用 / {mod.Scope}",
                    $"{modAssets} 贴图",
                    string.IsNullOrWhiteSpace(mod.Description) ? "-" : mod.Description);
            }
            _lblModsEmpty.Visible = _gridMods.Rows.Count == 0;
        }
    }

    public void RenderCommunityMods(IReadOnlyList<HubCommunityModItem> mods, string statusMessage, bool ok)
    {
        _lblSyncSummary.Text = statusMessage;
        _lblSyncSummary.ForeColor = ok ? HubTheme.StatusGreen : HubTheme.StatusRed;
        _gridMods.Rows.Clear();
        Color visualPink = ColorTranslator.FromHtml("#F472B6");
        foreach (HubCommunityModItem m in mods)
        {
            string visualBadge = m.IsVisualOnly ? "[🎨 纯视觉换肤] " : string.Empty;
            string localBadge = m.IsLocalInstalled ? "[本地] " : string.Empty;
            string tag = m.IsServerDefault ? "全服启用" : (m.IsInCommunityStore ? "社区" : "本地安装");
            string author = string.IsNullOrWhiteSpace(m.UploaderName) ? m.Author : m.UploaderName;
            int idx = _gridMods.Rows.Add(
                m.ModId,
                $"{visualBadge}{m.Name}",
                m.Version,
                $"{localBadge}{tag} · {author}",
                m.IsVisualOnly ? $"换肤贴图 {m.AssetCount} / ↓{m.DownloadCount}" : $"卡{m.CustomCardCount} / 图{m.AssetCount} / ↓{m.DownloadCount}",
                string.IsNullOrWhiteSpace(m.Description) ? "-" : m.Description);

            Color scopeCol = m.IsVisualOnly
                ? visualPink
                : (m.IsServerDefault ? HubTheme.GoldLight : HubTheme.StatusBlue);
            _gridMods.Rows[idx].Cells[1].Style.ForeColor = m.IsVisualOnly ? visualPink : HubTheme.TextPrimary;
            _gridMods.Rows[idx].Cells[1].Style.SelectionForeColor = m.IsVisualOnly ? visualPink : HubTheme.TextPrimary;
            _gridMods.Rows[idx].Cells[3].Style.ForeColor = scopeCol;
            _gridMods.Rows[idx].Cells[3].Style.SelectionForeColor = scopeCol;
        }
        _gridMods.ClearSelection();
        _lblModsEmpty.Visible = _gridMods.Rows.Count == 0;
    }

    private static (GoldCardPanel Card, Label ValueLabel) CreateMetricCard(
        string title, string initialValue, string hint, Color accentColor)
    {
        var card = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            AccentBarColor = accentColor,
            Padding = new Padding(18, 10, 14, 10)
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));

        var lblTitle = new Label
        {
            Text = title,
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        var lblValue = new Label
        {
            Text = initialValue,
            Font = HubTheme.FontMetric,
            ForeColor = HubTheme.GoldLight,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        var lblHint = new Label
        {
            Text = hint,
            Font = HubTheme.FontMonoSmall,
            ForeColor = HubTheme.TextMuted,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.BottomLeft,
            AutoEllipsis = true
        };

        layout.Controls.Add(lblTitle, 0, 0);
        layout.Controls.Add(lblValue, 0, 1);
        layout.Controls.Add(lblHint, 0, 2);
        card.Controls.Add(layout);
        return (card, lblValue);
    }
}
