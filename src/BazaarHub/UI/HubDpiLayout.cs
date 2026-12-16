using System.Drawing;

namespace BazaarHub.UI;

/// <summary>
/// 窗体 / 弹窗高 DPI 与工作区限幅计算结果（纯值对象，供运行时布局与 --self-test 无头验证共用）。
/// </summary>
public readonly record struct DpiClampedWindowMetrics(
    Size WindowSize,
    Size MinimumSize,
    bool NeedsVerticalScroll,
    bool NeedsHorizontalScroll);

/// <summary>
/// 统一高 DPI / 4K 缩放布局计算与防裁切辅助中枢：
/// - 针对 1080p / 2K / 4K（100% / 125% / 150% / 175% / 200% / 250%）提供纯数学确定性尺寸限幅，
///   确保窗体与弹窗永不越出显示器工作区、永不出现 MinimumSize &gt; WindowSize 异常；
/// - 提供动态文本折行绑定，彻底消灭硬编码 MaximumSize(476, 0) 在高 DPI 下文字挤压或溢出的问题。
/// </summary>
public static class HubDpiLayout
{
    public const float BaseDpi = 96f;
    public static readonly SizeF BaseDpiDimensions = new(BaseDpi, BaseDpi);

    /// <summary>
    /// 将 96 DPI 逻辑像素换算为目标 DPI 下的物理像素。
    /// </summary>
    public static int ScalePx(int logicalPx, float dpi)
    {
        float safeDpi = dpi >= 72f ? dpi : BaseDpi;
        return (int)Math.Round(logicalPx * (safeDpi / BaseDpi));
    }

    /// <summary>
    /// 将 96 DPI 逻辑尺寸换算为目标 DPI 下的物理尺寸。
    /// </summary>
    public static Size ScaleSize(Size logicalSize, float dpi)
        => new(ScalePx(logicalSize.Width, dpi), ScalePx(logicalSize.Height, dpi));

    /// <summary>
    /// 计算顶层主窗体在指定 DPI 与屏幕工作区下的安全尺寸与最小尺寸。
    /// </summary>
    public static DpiClampedWindowMetrics ComputeWindowMetrics(
        Size logicalPreferredSize,
        Size logicalMinSize,
        Rectangle workingArea,
        float dpi,
        int logicalMargin = 24)
    {
        Size scaledPref = ScaleSize(logicalPreferredSize, dpi);
        Size scaledMin = ScaleSize(logicalMinSize, dpi);
        int margin = Math.Max(8, ScalePx(logicalMargin, dpi));

        int availW = workingArea.Width > 0 ? Math.Max(320, workingArea.Width - margin) : scaledPref.Width;
        int availH = workingArea.Height > 0 ? Math.Max(260, workingArea.Height - margin) : scaledPref.Height;

        int finalW = Math.Min(scaledPref.Width, availW);
        int finalH = Math.Min(scaledPref.Height, availH);

        int minW = Math.Min(scaledMin.Width, finalW);
        int minH = Math.Min(scaledMin.Height, finalH);

        return new DpiClampedWindowMetrics(
            WindowSize: new Size(finalW, finalH),
            MinimumSize: new Size(minW, minH),
            NeedsVerticalScroll: finalH < scaledPref.Height,
            NeedsHorizontalScroll: finalW < scaledPref.Width);
    }

    /// <summary>
    /// 计算模态弹窗在指定 DPI 与工作区下的安全 ClientSize 与最小 ClientSize（自动扣除标题栏与边框开销）。
    /// </summary>
    public static DpiClampedWindowMetrics ComputeDialogClientMetrics(
        Size logicalPreferredClient,
        Size logicalMinClient,
        Rectangle workingArea,
        float dpi,
        Size? nonClientOverheadPx = null,
        int logicalMargin = 28)
    {
        Size overhead = nonClientOverheadPx ?? ScaleSize(new Size(18, 44), dpi);
        Size scaledPrefClient = ScaleSize(logicalPreferredClient, dpi);
        Size scaledMinClient = ScaleSize(logicalMinClient, dpi);
        int margin = Math.Max(8, ScalePx(logicalMargin, dpi));

        int maxClientW = workingArea.Width > 0
            ? Math.Max(300, workingArea.Width - margin - overhead.Width)
            : scaledPrefClient.Width;
        int maxClientH = workingArea.Height > 0
            ? Math.Max(240, workingArea.Height - margin - overhead.Height)
            : scaledPrefClient.Height;

        int finalClientW = Math.Min(scaledPrefClient.Width, maxClientW);
        int finalClientH = Math.Min(scaledPrefClient.Height, maxClientH);

        int minClientW = Math.Min(scaledMinClient.Width, finalClientW);
        int minClientH = Math.Min(scaledMinClient.Height, finalClientH);

        return new DpiClampedWindowMetrics(
            WindowSize: new Size(finalClientW, finalClientH),
            MinimumSize: new Size(minClientW, minClientH),
            NeedsVerticalScroll: finalClientH < scaledPrefClient.Height,
            NeedsHorizontalScroll: finalClientW < scaledPrefClient.Width);
    }

    /// <summary>
    /// 对已完成 AutoScale 的主窗体或弹窗执行工作区安全限幅，并在 Shown 与 DpiChanged 时自动重算防止越界。
    /// </summary>
    public static void ApplyClampedBounds(
        Form form,
        Size logicalPreferredSize,
        Size logicalMinSize,
        bool isClientSize)
    {
        void ApplyOnce()
        {
            if (form.IsDisposed || form.Disposing) return;
            Rectangle workArea = ResolveWorkingArea(form);
            float dpi = form.DeviceDpi > 0 ? form.DeviceDpi : BaseDpi;

            if (isClientSize)
            {
                Size overhead = form.IsHandleCreated
                    ? new Size(Math.Max(0, form.Width - form.ClientSize.Width), Math.Max(0, form.Height - form.ClientSize.Height))
                    : ScaleSize(new Size(18, 44), dpi);

                DpiClampedWindowMetrics m = ComputeDialogClientMetrics(
                    logicalPreferredSize,
                    logicalMinSize,
                    workArea,
                    dpi,
                    overhead);

                form.MinimumSize = new Size(m.MinimumSize.Width + overhead.Width, m.MinimumSize.Height + overhead.Height);
                form.ClientSize = m.WindowSize;
            }
            else
            {
                DpiClampedWindowMetrics m = ComputeWindowMetrics(
                    logicalPreferredSize,
                    logicalMinSize,
                    workArea,
                    dpi);

                form.MinimumSize = m.MinimumSize;
                form.Size = m.WindowSize;
            }

            if (form.IsHandleCreated && form.WindowState == FormWindowState.Normal)
            {
                ClampLocationToWorkArea(form, workArea);
            }
        }

        ApplyOnce();
        form.Shown += (_, _) => ApplyOnce();
        form.DpiChanged += (_, _) =>
        {
            if (!form.IsDisposed && !form.Disposing && form.IsHandleCreated)
            {
                try { form.BeginInvoke((Action)ApplyOnce); } catch { }
            }
        };
    }

    /// <summary>
    /// 绑定自动折行标签的最大宽度到其宿主容器的实际可用客户端宽度，彻底杜绝高 DPI 下的固定像素过窄/过宽折行。
    /// </summary>
    public static void BindResponsiveWrap(Label label, Control container, int logicalExtraReserve = 0)
    {
        label.AutoSize = true;

        void UpdateMaxWidth()
        {
            if (label.IsDisposed || container.IsDisposed) return;
            int avail = container.ClientSize.Width
                - container.Padding.Horizontal
                - label.Margin.Horizontal
                - HubTheme.Scale(container, logicalExtraReserve);
            int targetMaxW = Math.Max(HubTheme.Scale(container, 140), avail);
            if (label.MaximumSize.Width != targetMaxW)
            {
                label.MaximumSize = new Size(targetMaxW, 0);
            }
        }

        container.SizeChanged += (_, _) => UpdateMaxWidth();
        container.Layout += (_, _) => UpdateMaxWidth();
        container.HandleCreated += (_, _) => UpdateMaxWidth();
        UpdateMaxWidth();
    }

    private static Rectangle ResolveWorkingArea(Form form)
    {
        try
        {
            if (form.Owner != null && !form.Owner.IsDisposed && form.Owner.IsHandleCreated)
            {
                return Screen.FromControl(form.Owner).WorkingArea;
            }
            if (form.IsHandleCreated)
            {
                return Screen.FromControl(form).WorkingArea;
            }
            return Screen.FromPoint(Cursor.Position).WorkingArea;
        }
        catch
        {
            return Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1040);
        }
    }

    private static void ClampLocationToWorkArea(Form form, Rectangle workArea)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return;
        int x = form.Left;
        int y = form.Top;
        if (x + form.Width > workArea.Right) x = workArea.Right - form.Width;
        if (y + form.Height > workArea.Bottom) y = workArea.Bottom - form.Height;
        if (x < workArea.Left) x = workArea.Left;
        if (y < workArea.Top) y = workArea.Top;
        if (x != form.Left || y != form.Top)
        {
            form.Location = new Point(x, y);
        }
    }
}
