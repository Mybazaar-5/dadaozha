using System.Drawing;

namespace BazaarHub.UI;

/// <summary>
/// 页面 3：「工坊与编排」（双端 100% 同构 4 栏第 3 栏）。
/// 提供一键在系统外部浏览器打开创意工坊编辑器（/workshop）与种子/每日对手编排台（/planner），
/// 避免内嵌高内存浏览器控件，保持轻量零依赖与完整桌面编辑体验。
/// </summary>
public sealed class WorkshopAndPlannerPage : UserControl
{
    private readonly Label _lblServerHint;
    private readonly GoldButton _btnOpenWorkshop;
    private readonly GoldButton _btnOpenPlanner;

    public event Action? OpenWorkshopRequested;
    public event Action? OpenPlannerRequested;

    public WorkshopAndPlannerPage()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = HubTheme.BgWindow;
        Dock = DockStyle.Fill;
        DoubleBuffered = true;
        Padding = new Padding(24, 18, 24, 18);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        HubTheme.EnableDoubleBuffer(root);
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 240));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // ── 1. 顶部标题条 ────────────────────────────────────────────────
        var header = new SectionHeaderBar(
            "工坊与编排",
            "在系统外部浏览器中打开当前服务端的创意工坊编辑器（/workshop）与种子对手编排台（/planner）；单机模式将自动拉起本地服务端。");
        root.Controls.Add(header, 0, 0);

        // ── 2. 双主卡：创意工坊编辑器 + 种子与每日对手编排台 ──────────────
        var cardsGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 8, 0, 12)
        };
        cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        (GoldCardPanel workshopCard, _btnOpenWorkshop) = CreateToolCard(
            badge: "/workshop",
            accent: HubTheme.Gold,
            title: "创意工坊编辑器",
            description: "零代码可视化制作自定义物品、技能、奇遇事件与纯视觉换肤包，支持卡图上传、一键打包 .bazaarmod.zip 与热加载测试。",
            buttonText: "外部浏览器打开 /workshop",
            buttonVariant: GoldButtonVariant.PrimaryGold,
            onClick: () => OpenWorkshopRequested?.Invoke());
        workshopCard.Margin = new Padding(0, 0, 12, 0);

        (GoldCardPanel plannerCard, _btnOpenPlanner) = CreateToolCard(
            badge: "/planner",
            accent: HubTheme.StatusBlue,
            title: "种子与每日对手编排台",
            description: "定制对局种子、编排 1~10 天固定对手剧本、浏览蓝图与历史战报复盘；保存后在游戏内开局即刻生效。",
            buttonText: "外部浏览器打开 /planner",
            buttonVariant: GoldButtonVariant.OutlineGold,
            onClick: () => OpenPlannerRequested?.Invoke());
        plannerCard.Margin = new Padding(0);

        cardsGrid.Controls.Add(workshopCard, 0, 0);
        cardsGrid.Controls.Add(plannerCard, 1, 0);
        root.Controls.Add(cardsGrid, 0, 1);

        // ── 3. 底部说明卡（展示当前目标地址与使用说明） ──────────────────
        var tipCard = new GoldCardPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(18, 14, 18, 14),
            Margin = new Padding(0)
        };
        var tipLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Color.Transparent
        };
        tipLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        _lblServerHint = new Label
        {
            Text = "当前目标服务：等待探测...",
            Font = HubTheme.FontBodyBold,
            ForeColor = HubTheme.GoldLight,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        var lblGuide = new Label
        {
            Text = "说明：\n• 局内按 F8 聚焦高频玩法操作（模式玩法 / 沙盒发卡 / Mod / 社交），游戏设置已归入原版「ESC → 设置 → 大盗扎」。\n• 创作/编排类大屏重交互工具统一从本页外跳系统浏览器，享受完整键鼠与多标签体验，且不占用游戏与启动器常驻内存。",
            Font = HubTheme.FontSmall,
            ForeColor = HubTheme.TextSecondary,
            AutoSize = true,
            MaximumSize = new Size(880, 0)
        };
        tipLayout.Controls.Add(_lblServerHint, 0, 0);
        tipLayout.Controls.Add(lblGuide, 0, 1);
        tipCard.Controls.Add(tipLayout);
        root.Controls.Add(tipCard, 0, 2);

        Controls.Add(root);
    }

    public void UpdateTargetServerDisplay(string modeLabel, string? serverBase)
    {
        if (IsDisposed || Disposing) return;
        string target = string.IsNullOrWhiteSpace(serverBase)
            ? "纯净官方模式（点击按钮将提示自动拉起本地单机服务端）"
            : $"{serverBase.TrimEnd('/')}/workshop/  ｜  {serverBase.TrimEnd('/')}/planner/";
        _lblServerHint.Text = $"当前连接模式：{modeLabel}  ·  目标入口：{target}";
    }

    public void SetOpeningBusy(bool busy)
    {
        if (IsDisposed || Disposing) return;
        _btnOpenWorkshop.Enabled = !busy;
        _btnOpenPlanner.Enabled = !busy;
    }

    private static (GoldCardPanel Card, GoldButton ActionButton) CreateToolCard(
        string badge,
        Color accent,
        string title,
        string description,
        string buttonText,
        GoldButtonVariant buttonVariant,
        Action onClick)
    {
        var card = new GoldCardPanel
        {
            Dock = DockStyle.Fill,
            AccentBarColor = accent,
            Padding = new Padding(20, 16, 20, 16)
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        var pill = new StatusPill { Height = 22, Margin = new Padding(0, 2, 0, 0) };
        pill.SetState(accent == HubTheme.Gold ? PillTone.Gold : PillTone.Blue, badge, showDot: false, icon: HubIconKind.Workshop);

        var lblTitle = new Label
        {
            Text = title,
            Font = HubTheme.FontCardTitle,
            ForeColor = HubTheme.TextPrimary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };

        var lblDesc = new Label
        {
            Text = description,
            Font = HubTheme.FontBody,
            ForeColor = HubTheme.TextSecondary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopLeft
        };

        var btn = new GoldButton
        {
            Text = buttonText,
            Variant = buttonVariant,
            Icon = HubIconKind.Workshop,
            Dock = DockStyle.Left,
            Width = 236,
            Height = 38,
            Margin = new Padding(0, 2, 0, 0)
        };
        btn.Click += (_, _) => onClick();

        layout.Controls.Add(pill, 0, 0);
        layout.Controls.Add(lblTitle, 0, 1);
        layout.Controls.Add(lblDesc, 0, 2);
        layout.Controls.Add(btn, 0, 3);
        card.Controls.Add(layout);
        return (card, btn);
    }
}
