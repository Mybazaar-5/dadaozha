using System.Diagnostics;
using System.Drawing;
using System.Reflection;

namespace BazaarHub.UI;

/// <summary>
/// 「请作者喝杯咖啡 · 自愿赞助支持 &amp; 捐赠致谢墙」暗金模态弹窗。
/// 赞助码图片已直接作为程序集内嵌资源打包（零外部文件依赖）。
/// </summary>
public sealed class SponsorDialog : Form
{
    public const string EmbeddedQrResourceName = "BazaarHub.Resources.sponsor_qr.png";
    public const string QqGroupNumber = "1130986925";
    public const string QqGroupJoinUrl = "https://qm.qq.com/q/fdzbOSoPug";
    public const string VoluntaryNoticeText =
        "本项目永久开源免费，赞助完全自愿、无任何付费门槛，感谢请作者喝杯咖啡，支持项目长期更新与维护";
    public const string DonorWallText =
        "平福（捐赠九次）、Octp、知命不保、木叶的秋、Mr.WaveYerh、Mbird🈷鳥、花瓣脱离花蕊（捐赠三次 & 阿里云 OSS 赞助）、烟雨风痕、宣。鼎、十八、一条小鼬鼬、idéal noir，以及四位没留名字的好心人（其中一位已捐赠两次）";
    public const string DonorNoteText =
        "排名不分先后，赞助时欢迎备注昵称，将录入下期致谢墙";

    private readonly Action<string>? _onCopyQqGroup;
    private readonly GoldButton _btnCopyQq;
    private readonly System.Windows.Forms.Timer _copyResetTimer;
    private Bitmap? _qrBitmap;

    public SponsorDialog(Action<string>? onCopyQqGroup = null)
    {
        _onCopyQqGroup = onCopyQqGroup;
        SuspendLayout();

        Text = "请作者喝杯咖啡 · 自愿赞助与捐赠致谢墙";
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
        ClientSize = new Size(740, 720);

        HandleCreated += (_, _) => HubTheme.ApplyDarkWindowChrome(this);
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
        };

        _copyResetTimer = new System.Windows.Forms.Timer { Interval = 2400 };

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = HubTheme.BgWindow,
            Padding = new Padding(18, 16, 18, 16),
            Margin = new Padding(0)
        };
        HubTheme.EnableDoubleBuffer(root);
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 头部标题 + 自愿声明
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));  // 双码大图
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 捐赠致谢墙
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));      // 底部按钮栏

        // ── 1. 顶部标题与自愿声明 ────────────────────────────────────────
        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 10)
        };

        var lblTitle = new Label
        {
            Text = "☕ 请作者喝杯咖啡 · 自愿赞助支持",
            Font = HubTheme.FontPageTitle,
            ForeColor = HubTheme.GoldLight,
            BackColor = Color.Transparent,
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(0, 0, 0, 6)
        };

        var lblSubtitle = new Label
        {
            Text = VoluntaryNoticeText,
            Font = HubTheme.FontBody,
            ForeColor = HubTheme.TextSecondary,
            BackColor = Color.Transparent,
            Dock = DockStyle.Top,
            AutoSize = true
        };
        HubDpiLayout.BindResponsiveWrap(lblSubtitle, headerPanel);

        headerPanel.Controls.Add(lblSubtitle);
        headerPanel.Controls.Add(lblTitle);

        // ── 2. 嵌入式双码大图展示卡片 ────────────────────────────────────
        var qrCard = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            CornerRadius = 12,
            CardBackColor = ColorTranslator.FromHtml("#12100E"),
            CardTopColor = ColorTranslator.FromHtml("#181410"),
            Padding = new Padding(10),
            Margin = new Padding(0, 0, 0, 12)
        };

        _qrBitmap = LoadEmbeddedSponsorQrBitmap();
        if (_qrBitmap != null)
        {
            var picQr = new PictureBox
            {
                Dock = DockStyle.Fill,
                Image = _qrBitmap,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.Transparent
            };
            qrCard.Controls.Add(picQr);
        }
        else
        {
            var lblFallback = new Label
            {
                Text = "未能在程序集内加载赞赏码图片，请查看解压目录根路径的「请作者喝杯咖啡_赞助码.png」。",
                Font = HubTheme.FontBody,
                ForeColor = HubTheme.StatusYellow,
                BackColor = Color.Transparent,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter
            };
            qrCard.Controls.Add(lblFallback);
        }

        // ── 3. 捐赠致谢墙卡片 ────────────────────────────────────────────
        var donorCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            CornerRadius = 10,
            CardBackColor = HubTheme.Surface2,
            CardTopColor = HubTheme.Surface2Top,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 12)
        };

        var donorLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        donorLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var lblDonorTitle = new Label
        {
            Text = "💖 捐赠致谢墙",
            Font = HubTheme.FontSectionTitle,
            ForeColor = HubTheme.GoldLight,
            BackColor = Color.Transparent,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        };
        var lblDonorNames = new Label
        {
            Text = DonorWallText,
            Font = HubTheme.FontCardTitle,
            ForeColor = HubTheme.GoldBright,
            BackColor = Color.Transparent,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        };
        HubDpiLayout.BindResponsiveWrap(lblDonorNames, donorCard, logicalExtraReserve: 24);
        var lblDonorNote = new Label
        {
            Text = DonorNoteText,
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            BackColor = Color.Transparent,
            AutoSize = true,
            Margin = new Padding(0)
        };
        HubDpiLayout.BindResponsiveWrap(lblDonorNote, donorCard, logicalExtraReserve: 24);

        donorLayout.Controls.Add(lblDonorTitle, 0, 0);
        donorLayout.Controls.Add(lblDonorNames, 0, 1);
        donorLayout.Controls.Add(lblDonorNote, 0, 2);
        donorCard.Controls.Add(donorLayout);

        // ── 4. 底部操作栏 ────────────────────────────────────────────────
        var footerBar = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        footerBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footerBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footerBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _btnCopyQq = new GoldButton
        {
            Text = $"💬 一键加群 {QqGroupNumber}",
            Variant = GoldButtonVariant.OutlineGold,
            Icon = HubIconKind.Copy,
            AutoSize = true,
            LogicalMinWidth = 200,
            LogicalMinHeight = 36,
            Margin = new Padding(0)
        };
        _btnCopyQq.Click += (_, _) => HandleCopyQqGroupClick();
        _copyResetTimer.Tick += (_, _) =>
        {
            _copyResetTimer.Stop();
            if (!IsDisposed && !_btnCopyQq.IsDisposed)
            {
                _btnCopyQq.Variant = GoldButtonVariant.OutlineGold;
                _btnCopyQq.Text = $"💬 一键加群 {QqGroupNumber}";
            }
        };

        var btnClose = new GoldButton
        {
            Text = "关闭",
            Variant = GoldButtonVariant.PrimaryGold,
            AutoSize = true,
            LogicalMinWidth = 100,
            LogicalMinHeight = 36,
            Margin = new Padding(0)
        };
        btnClose.Click += (_, _) => Close();

        footerBar.Controls.Add(_btnCopyQq, 0, 0);
        footerBar.Controls.Add(btnClose, 2, 0);

        root.Controls.Add(headerPanel, 0, 0);
        root.Controls.Add(qrCard, 0, 1);
        root.Controls.Add(donorCard, 0, 2);
        root.Controls.Add(footerBar, 0, 3);
        Controls.Add(root);

        AutoScaleDimensions = HubDpiLayout.BaseDpiDimensions;
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(false);
        PerformLayout();

        HubDpiLayout.ApplyClampedBounds(
            this,
            logicalPreferredSize: new Size(740, 720),
            logicalMinSize: new Size(540, 480),
            isClientSize: true);
    }

    private void HandleCopyQqGroupClick()
    {
        bool copied = false;
        try
        {
            Clipboard.SetText(QqGroupNumber);
            copied = true;
            _btnCopyQq.Variant = GoldButtonVariant.SuccessGreen;
            _btnCopyQq.Text = $"✓ 已复制 {QqGroupNumber}";
            _copyResetTimer.Stop();
            _copyResetTimer.Start();
            _onCopyQqGroup?.Invoke(QqGroupNumber);
        }
        catch
        {
            // 剪贴板占用时静默继续尝试打开一键加群链接
        }

        bool launched = TryOpenQqGroupJoinUrl();
        if (!copied && !launched)
        {
            MessageBox.Show(
                this,
                $"请手动搜索 QQ 交流群号：{QqGroupNumber}（大盗扎交流群）",
                "QQ 交流群",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
    }

    /// <summary>
    /// 使用系统默认浏览器唤起官方一键加群页面，失败时静默返回 false。
    /// </summary>
    public static bool TryOpenQqGroupJoinUrl()
    {
        try
        {
            Process.Start(new ProcessStartInfo(QqGroupJoinUrl) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 从当前程序集加载嵌入的赞赏码位图（调用方负责 Dispose）。
    /// </summary>
    public static Bitmap? LoadEmbeddedSponsorQrBitmap()
    {
        try
        {
            Assembly asm = typeof(SponsorDialog).Assembly;
            using Stream? stream = asm.GetManifestResourceStream(EmbeddedQrResourceName);
            if (stream == null) return null;

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;
            using var tmp = Image.FromStream(ms);
            return new Bitmap(tmp);
        }
        catch
        {
            return null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _copyResetTimer.Stop();
            _copyResetTimer.Dispose();
        }

        base.Dispose(disposing);

        if (disposing)
        {
            Bitmap? bmp = _qrBitmap;
            _qrBitmap = null;
            bmp?.Dispose();
        }
    }
}
