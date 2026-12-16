using System.Drawing;
using BazaarHub.Models;
using BazaarHub.Services;

namespace BazaarHub.UI;

/// <summary>
/// 页面 4：「存档与诊断」（双端 100% 同构 4 栏第 4 栏）。
/// 整合独立保档导出/导入与残留清理、4 项实时环境体检、黑匣子云上报、实时终端日志与本体性能调优二级入口。
/// </summary>
public sealed class DiagnosticsPage : UserControl
{
    private readonly StatusPill _pillCheckGame;
    private readonly Label _lblCheckGameDetail;
    private readonly StatusPill _pillCheckBep;
    private readonly Label _lblCheckBepDetail;
    private readonly StatusPill _pillCheckServer;
    private readonly Label _lblCheckServerDetail;
    private readonly StatusPill _pillCheckStandalone;
    private readonly Label _lblCheckStandaloneDetail;

    private readonly StatusPill _pillSaveBadge;
    private readonly Label _lblSaveDirPath;
    private readonly GoldButton _btnExportSave;
    private readonly GoldButton _btnImportSave;
    private readonly GoldButton _btnCleanResiduals;

    private readonly StatusPill _pillLogCount;
    private readonly RichTextBox _logBox;
    private readonly GoldButton _btnExportZip;
    private readonly GoldButton _btnCopyBundle;
    private readonly GoldButton _btnUploadBundle;
    private readonly List<string> _logBuffer = new();

    public event Action? OpenGameDirRequested;
    public event Action? OpenBepInExLogDirRequested;
    public event Action? OpenUnityLogDirRequested;
    public event Action? NetworkTestRequested;
    public event Action? ExportDiagnosticsRequested;
    public event Action? CopyCompactBundleRequested;
    public event Action? UploadDiagnosticsRequested;
    public event Action? ExportSaveBackupRequested;
    public event Action? ImportSaveBackupRequested;
    public event Action? OpenSaveDirRequested;
    public event Action? CleanResidualsRequested;
    public event Action? ShowUpdateGuideRequested;
    public event Action? OpenPerformanceTunerRequested;

    public DiagnosticsPage()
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
            RowCount = 5,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        HubTheme.EnableDoubleBuffer(root);
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 标题 + 本体性能调优 + 一键导出 ZIP
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 独立保档导出/导入与残留清理卡
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 4 张自检体检卡
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 自适应快捷工具栏（防截断）
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // 深色等宽日志终端

        // ── 1. 顶部标题条与主操作 ────────────────────────────────────────
        var btnPerfTuning = new GoldButton
        {
            Text = "本体性能调优",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Tuning,
            AutoSize = true,
            LogicalMinWidth = 124,
            LogicalMinHeight = 34,
            Margin = new Padding(0, 0, 8, 2)
        };
        btnPerfTuning.Click += (_, _) => OpenPerformanceTunerRequested?.Invoke();

        _btnExportZip = new GoldButton
        {
            Text = "导出日志压缩包 (ZIP)",
            Variant = GoldButtonVariant.PrimaryGold,
            Icon = HubIconKind.Download,
            AutoSize = true,
            LogicalMinWidth = 168,
            LogicalMinHeight = 34,
            Margin = new Padding(0, 0, 0, 2)
        };
        _btnExportZip.Click += (_, _) => ExportDiagnosticsRequested?.Invoke();

        var header = new SectionHeaderBar(
            "存档与诊断",
            "管理游戏存档、检查运行环境，以及在遇到问题时导出或上传日志。",
            btnPerfTuning, _btnExportZip);
        root.Controls.Add(header, 0, 0);

        // ── 1.5 独立用户保档与清理卡片 ────────────────────────────────────
        var saveCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            AccentBarColor = HubTheme.StatusGreen,
            Padding = new Padding(16, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 10)
        };
        var saveLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        saveLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var saveTopRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 6)
        };
        saveTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        saveTopRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _pillSaveBadge = new StatusPill { Height = 24, Margin = new Padding(0, 2, 10, 0) };
        _pillSaveBadge.SetState(PillTone.Green, "独立目录自动保档", showDot: true);

        _lblSaveDirPath = new Label
        {
            Text = $"存档目录：{StandaloneServerHost.GetDefaultPersistentStateDirectory()}",
            Font = HubTheme.FontMonoSmall,
            ForeColor = HubTheme.TextSecondary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        saveTopRow.Controls.Add(_pillSaveBadge, 0, 0);
        saveTopRow.Controls.Add(_lblSaveDirPath, 1, 0);

        var saveBtnFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };

        _btnExportSave = new GoldButton
        {
            Text = "导出存档 (.bazaarsave.zip)",
            Variant = GoldButtonVariant.PrimaryGold,
            Icon = HubIconKind.Download,
            AutoSize = true,
            LogicalMinWidth = 172,
            LogicalMinHeight = 32,
            Margin = new Padding(0, 2, 8, 2)
        };
        _btnExportSave.Click += (_, _) => ExportSaveBackupRequested?.Invoke();

        _btnImportSave = new GoldButton
        {
            Text = "导入存档",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Upload,
            AutoSize = true,
            LogicalMinWidth = 96,
            LogicalMinHeight = 32,
            Margin = new Padding(0, 2, 8, 2)
        };
        _btnImportSave.Click += (_, _) => ImportSaveBackupRequested?.Invoke();

        var btnOpenSaveDir = new GoldButton
        {
            Text = "打开存档目录",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Folder,
            AutoSize = true,
            LogicalMinWidth = 114,
            LogicalMinHeight = 32,
            Margin = new Padding(0, 2, 8, 2)
        };
        btnOpenSaveDir.Click += (_, _) => OpenSaveDirRequested?.Invoke();

        _btnCleanResiduals = new GoldButton
        {
            Text = "清理更新残留",
            Variant = GoldButtonVariant.SubtleDark,
            Icon = HubIconKind.Refresh,
            AutoSize = true,
            LogicalMinWidth = 114,
            LogicalMinHeight = 32,
            Margin = new Padding(0, 2, 8, 2)
        };
        _btnCleanResiduals.Click += (_, _) => CleanResidualsRequested?.Invoke();

        var btnGuide = new GoldButton
        {
            Text = "更新与存档说明",
            Variant = GoldButtonVariant.Ghost,
            AutoSize = true,
            LogicalMinWidth = 114,
            LogicalMinHeight = 32,
            Margin = new Padding(0, 2, 0, 2)
        };
        btnGuide.Click += (_, _) => ShowUpdateGuideRequested?.Invoke();

        saveBtnFlow.Controls.AddRange(new Control[] { _btnExportSave, _btnImportSave, btnOpenSaveDir, _btnCleanResiduals, btnGuide });
        saveLayout.Controls.Add(saveTopRow, 0, 0);
        saveLayout.Controls.Add(saveBtnFlow, 0, 1);
        saveCard.Controls.Add(saveLayout);
        root.Controls.Add(saveCard, 0, 1);

        // ── 2. 4 项环境自检状态卡片 ──────────────────────────────────────
        var healthGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 112,
            ColumnCount = 4,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 10)
        };
        for (int i = 0; i < 4; i++)
        {
            healthGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        }

        (GoldCardPanel hc1, _pillCheckGame, _lblCheckGameDetail) = CreateHealthCard("游戏本体目录", "等待检测", "扫描 TheBazaar.exe 中...");
        hc1.Margin = new Padding(0, 0, 10, 0);

        (GoldCardPanel hc2, _pillCheckBep, _lblCheckBepDetail) = CreateHealthCard("游戏插件", "等待检测", "检查插件安装状态...");
        hc2.Margin = new Padding(0, 0, 10, 0);

        (GoldCardPanel hc3, _pillCheckServer, _lblCheckServerDetail) = CreateHealthCard("当前目标服务端", "测速中", "正在检测服务器连接...");
        hc3.Margin = new Padding(0, 0, 10, 0);

        (GoldCardPanel hc4, _pillCheckStandalone, _lblCheckStandaloneDetail) = CreateHealthCard("本地单机托管服", "待机中", "未拉起本地托管进程");
        hc4.Margin = new Padding(0);

        healthGrid.Controls.Add(hc1, 0, 0);
        healthGrid.Controls.Add(hc2, 1, 0);
        healthGrid.Controls.Add(hc3, 2, 0);
        healthGrid.Controls.Add(hc4, 3, 0);
        root.Controls.Add(healthGrid, 0, 2);

        // ── 3. 自适应快捷操作栏（WrapContents = true 保证绝不截断）────────
        var barCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(12, 8, 12, 8),
            Margin = new Padding(0, 0, 0, 10)
        };
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };

        var btnNetTest = new GoldButton { Text = "全节点网络测速", Variant = GoldButtonVariant.OutlineGold, Icon = HubIconKind.Refresh, AutoSize = true, LogicalMinWidth = 132, LogicalMinHeight = 32, Margin = new Padding(0, 2, 8, 2) };
        btnNetTest.Click += (_, _) => NetworkTestRequested?.Invoke();

        var btnOpenGame = new GoldButton { Text = "打开游戏目录", Variant = GoldButtonVariant.SubtleDark, Icon = HubIconKind.Folder, AutoSize = true, LogicalMinWidth = 120, LogicalMinHeight = 32, Margin = new Padding(0, 2, 8, 2) };
        btnOpenGame.Click += (_, _) => OpenGameDirRequested?.Invoke();

        var btnOpenBep = new GoldButton { Text = "插件日志目录", Variant = GoldButtonVariant.SubtleDark, Icon = HubIconKind.Folder, AutoSize = true, LogicalMinWidth = 120, LogicalMinHeight = 32, Margin = new Padding(0, 2, 8, 2) };
        btnOpenBep.Click += (_, _) => OpenBepInExLogDirRequested?.Invoke();

        var btnOpenUnity = new GoldButton { Text = "游戏日志目录", Variant = GoldButtonVariant.SubtleDark, Icon = HubIconKind.Folder, AutoSize = true, LogicalMinWidth = 120, LogicalMinHeight = 32, Margin = new Padding(0, 2, 8, 2) };
        btnOpenUnity.Click += (_, _) => OpenUnityLogDirRequested?.Invoke();

        var btnCopyLogs = new GoldButton { Text = "复制全部日志", Variant = GoldButtonVariant.SubtleDark, Icon = HubIconKind.Copy, AutoSize = true, LogicalMinWidth = 120, LogicalMinHeight = 32, Margin = new Padding(0, 2, 8, 2) };
        btnCopyLogs.Click += (_, _) => CopyLogsToClipboard();

        _btnCopyBundle = new GoldButton { Text = "复制问题日志", Variant = GoldButtonVariant.OutlineGold, Icon = HubIconKind.Copy, AutoSize = true, LogicalMinWidth = 120, LogicalMinHeight = 32, Margin = new Padding(0, 2, 8, 2) };
        _btnCopyBundle.Click += (_, _) => CopyCompactBundleRequested?.Invoke();

        _btnUploadBundle = new GoldButton { Text = "上传问题日志", Variant = GoldButtonVariant.SubtleDark, Icon = HubIconKind.Diagnostics, AutoSize = true, LogicalMinWidth = 120, LogicalMinHeight = 32, Margin = new Padding(0, 2, 8, 2) };
        _btnUploadBundle.Click += (_, _) => UploadDiagnosticsRequested?.Invoke();

        var btnClear = new GoldButton { Text = "清空视图", Variant = GoldButtonVariant.Ghost, AutoSize = true, LogicalMinWidth = 84, LogicalMinHeight = 32, Margin = new Padding(0, 2, 0, 2) };

        flow.Controls.AddRange(new Control[] { btnNetTest, btnOpenGame, btnOpenBep, btnOpenUnity, btnCopyLogs, _btnCopyBundle, _btnUploadBundle, btnClear });
        barCard.Controls.Add(flow);
        root.Controls.Add(barCard, 0, 3);

        // ── 4. 深色等宽日志终端卡片 ──────────────────────────────────────
        var logCard = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 12, 14, 14),
            Margin = new Padding(0)
        };

        var logHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 28,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 8)
        };
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        logHeader.Controls.Add(new Label
        {
            Text = "运行日志",
            Font = HubTheme.FontSectionTitle,
            ForeColor = HubTheme.TextPrimary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);

        _pillLogCount = new StatusPill { Height = 22, Margin = new Padding(8, 3, 0, 0) };
        _pillLogCount.SetState(PillTone.Neutral, "0 条记录", showDot: false, icon: HubIconKind.Diagnostics);
        logHeader.Controls.Add(_pillLogCount, 1, 0);

        var terminalFrame = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            CornerRadius = 8,
            CardBackColor = HubTheme.BgInput,
            CardTopColor = HubTheme.BgInput,
            Padding = new Padding(10, 8, 6, 8),
            Margin = new Padding(0)
        };

        _logBox = new RichTextBox
        {
            Dock = DockStyle.Fill,
            BackColor = HubTheme.BgInput,
            ForeColor = HubTheme.TextPrimary,
            Font = HubTheme.FontMono,
            BorderStyle = BorderStyle.None,
            ReadOnly = true,
            WordWrap = true,
            HideSelection = false
        };
        HubTheme.ApplyDarkScrollBar(_logBox);

        btnClear.Click += (_, _) =>
        {
            if (IsDisposed || Disposing || _logBox.IsDisposed || _pillLogCount.IsDisposed) return;
            _logBox.Clear();
            _pillLogCount.SetState(PillTone.Neutral, "视图已清空", showDot: false, icon: HubIconKind.Diagnostics);
        };

        terminalFrame.Controls.Add(_logBox);
        logCard.Controls.Add(terminalFrame);
        logCard.Controls.Add(logHeader);
        root.Controls.Add(logCard, 0, 4);

        Controls.Add(root);

        AutoScaleDimensions = HubDpiLayout.BaseDpiDimensions;
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(false);
        PerformLayout();
    }

    public void SetSaveStateDirectory(string stateDir, bool hasDatabase)
    {
        if (IsDisposed || Disposing) return;
        _lblSaveDirPath.Text = $"存档目录：{stateDir}";
        if (hasDatabase)
        {
            _pillSaveBadge.SetState(PillTone.Green, "独立目录已就绪", showDot: true);
        }
        else
        {
            _pillSaveBadge.SetState(PillTone.Gold, "独立目录待建档", showDot: true);
        }
    }

    public void SetSaveBackupBusy(bool busy)
    {
        if (IsDisposed || Disposing) return;
        _btnExportSave.Enabled = !busy;
        _btnImportSave.Enabled = !busy;
        _btnCleanResiduals.Enabled = !busy;
    }

    public void UpdateHealthCards(
        GameInstallInfo? install,
        string serverStatusTitle,
        string serverStatusDetail,
        PillTone serverTone,
        bool standaloneRunning,
        string? standaloneDetail = null)
    {
        if (install == null || !install.IsValidGameInstall)
        {
            _pillCheckGame.SetState(PillTone.Amber, "未定位目录", showDot: true);
            _lblCheckGameDetail.Text = "请在首页自动探测或手动选择 TheBazaar.exe 所在目录";
            _pillCheckBep.SetState(PillTone.Neutral, "待检测", showDot: true);
            _lblCheckBepDetail.Text = "定位游戏目录后自动校验插件完整性";
        }
        else
        {
            _pillCheckGame.SetState(PillTone.Green, "本体有效", showDot: true);
            _lblCheckGameDetail.Text = install.GameDirectory;

            if (install.IsBepInExReady && install.IsPluginOutdated)
            {
                string oldVer = string.IsNullOrWhiteSpace(install.DisplayPluginVersion)
                    ? "插件待更新"
                    : $"待更新 v{install.DisplayPluginVersion}";
                string targetVer = SemVerComparer.FormatDisplayVersion(LauncherConstants.HubVersion);
                _pillCheckBep.SetState(PillTone.Amber, oldVer, showDot: true);
                _lblCheckBepDetail.Text = $"游戏内旧版插件 v{install.DisplayPluginVersion}（当前 Hub v{targetVer}），启动或同步插件时将更新本地插件";
            }
            else if (install.IsBepInExReady)
            {
                string ver = string.IsNullOrWhiteSpace(install.DisplayPluginVersion)
                    ? "已就绪"
                    : $"插件 v{install.DisplayPluginVersion}";
                _pillCheckBep.SetState(PillTone.Green, ver, showDot: true);
                _lblCheckBepDetail.Text = "插件组件完整，已就绪";
            }
            else
            {
                _pillCheckBep.SetState(PillTone.Amber, "缺少组件", showDot: true);
                _lblCheckBepDetail.Text = "缺少必要插件文件，启动时会自动补齐";
            }
        }

        _pillCheckServer.SetState(serverTone, serverStatusTitle, showDot: true);
        _lblCheckServerDetail.Text = serverStatusDetail;

        if (standaloneRunning)
        {
            _pillCheckStandalone.SetState(PillTone.Green, "运行中", showDot: true);
            _lblCheckStandaloneDetail.Text = string.IsNullOrWhiteSpace(standaloneDetail)
                ? "本机 127.0.0.1:8080 托管运行中"
                : standaloneDetail;
        }
        else
        {
            _pillCheckStandalone.SetState(PillTone.Neutral, "未启动", showDot: true);
            _lblCheckStandaloneDetail.Text = "切至单机模式启动游戏时自动拉起";
        }
    }

    public IReadOnlyList<string> GetAllLogsSnapshot()
    {
        lock (_logBuffer)
        {
            return _logBuffer.ToList();
        }
    }

    public void SetExportBusy(bool busy)
    {
        _btnExportZip.Enabled = !busy;
        _btnExportZip.Text = busy ? "正在导出日志..." : "导出日志压缩包 (ZIP)";
        _btnCopyBundle.Enabled = !busy;
        _btnUploadBundle.Enabled = !busy;
    }

    /// <summary>
    /// 控制「手动上报诊断包」按钮可见性：仅当存在外置预设云服（hub-presets.json）时展示，
    /// 开源无预设态优雅隐藏，避免引导玩家触发必然降级的远端上报。
    /// </summary>
    public void SetRemoteUploadAvailable(bool available)
    {
        _btnUploadBundle.Visible = available;
    }

    public void AppendLog(string message)
    {
        string stamped = $"[{DateTime.Now:HH:mm:ss}] {message}";
        int totalCount;
        lock (_logBuffer)
        {
            _logBuffer.Add(stamped);
            if (_logBuffer.Count > 2000)
            {
                _logBuffer.RemoveAt(0);
            }
            totalCount = _logBuffer.Count;
        }

        if (IsDisposed || Disposing) return;

        Control marshaler = FindForm() ?? (Control)this;
        if (marshaler.IsDisposed || marshaler.Disposing) return;

        if (marshaler.InvokeRequired)
        {
            if (!marshaler.IsHandleCreated) return;
            try
            {
                marshaler.BeginInvoke(new Action(() => AppendLogOnUiThread(stamped, totalCount)));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }
        else
        {
            AppendLogOnUiThread(stamped, totalCount);
        }
    }

    private void AppendLogOnUiThread(string line, int totalCount)
    {
        if (IsDisposed || Disposing || _logBox.IsDisposed || _pillLogCount.IsDisposed) return;

        Color color = HubTheme.TextPrimary;
        if (line.Contains("[错误]", StringComparison.Ordinal) || line.Contains("/ERR]", StringComparison.Ordinal))
        {
            color = HubTheme.StatusRed;
        }
        else if (line.Contains("[警告]", StringComparison.Ordinal))
        {
            color = HubTheme.StatusYellow;
        }
        else if (line.Contains("[成功]", StringComparison.Ordinal))
        {
            color = HubTheme.StatusGreen;
        }
        else if (line.Contains("[同步]", StringComparison.Ordinal) || line.Contains("[性能调优]", StringComparison.Ordinal))
        {
            color = HubTheme.GoldLight;
        }
        else if (line.Contains("[单机服]", StringComparison.Ordinal) || line.Contains("[启动]", StringComparison.Ordinal) || line.Contains("[托管]", StringComparison.Ordinal))
        {
            color = HubTheme.StatusBlue;
        }
        else if (line.Contains("[测速]", StringComparison.Ordinal) || line.Contains("[工坊]", StringComparison.Ordinal) || line.Contains("[社区 Mod]", StringComparison.Ordinal))
        {
            color = HubTheme.StatusPurple;
        }

        _logBox.SelectionStart = _logBox.TextLength;
        _logBox.SelectionLength = 0;
        _logBox.SelectionColor = color;
        _logBox.AppendText(line + Environment.NewLine);
        _logBox.SelectionColor = _logBox.ForeColor;
        _logBox.ScrollToCaret();

        _pillLogCount.SetState(PillTone.Neutral, $"{totalCount} 条记录", showDot: false, icon: HubIconKind.Diagnostics);
    }

    private void CopyLogsToClipboard()
    {
        if (IsDisposed || Disposing || _logBox.IsDisposed) return;
        string text = _logBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            Clipboard.SetText(text);
            AppendLog("[信息] 已将当前终端日志复制到剪贴板。");
        }
        catch
        {
            // 忽略剪贴板占用异常
        }
    }

    private static (GoldCardPanel Card, StatusPill Pill, Label Detail) CreateHealthCard(
        string title, string initialBadge, string initialDetail)
    {
        var card = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 10, 14, 10)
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
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        layout.Controls.Add(new Label
        {
            Text = title,
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            BackColor = Color.Transparent,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);

        var pillWrap = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 2, 0, 0)
        };
        var pill = new StatusPill { Height = 24, Margin = new Padding(0) };
        pill.SetState(PillTone.Neutral, initialBadge, showDot: true);
        pillWrap.Controls.Add(pill);
        layout.Controls.Add(pillWrap, 0, 1);

        var detail = new Label
        {
            Text = initialDetail,
            Font = HubTheme.FontCaption,
            ForeColor = HubTheme.TextMuted,
            BackColor = Color.Transparent,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopLeft,
            Padding = new Padding(0, 2, 0, 0),
            AutoEllipsis = true
        };
        layout.Controls.Add(detail, 0, 2);

        card.Controls.Add(layout);
        return (card, pill, detail);
    }
}
