using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using TDExpress.Core;

namespace TDExpress;

/// <summary>流程里的一步在界面上的状态。</summary>
public enum StepState { Pending, Running, Done, Failed, Skipped }

/// <summary>步骤条上的一个节点。</summary>
public sealed class StepVm : ObservableObject
{
    public StepVm(PipelineStep step)
    {
        Step = step;
        Name = BuildResult.StageName(step);
    }

    public PipelineStep Step { get; }
    public string Name { get; }

    private StepState _state = StepState.Pending;
    public StepState State { get => _state; set => Set(ref _state, value); }

    private double? _seconds;
    public double? Seconds { get => _seconds; set => Set(ref _seconds, value); }

    /// <summary>圆点下面那行小字。</summary>
    public string Detail => State switch
    {
        StepState.Running => "进行中…",
        StepState.Done => Seconds is double s ? $"完成 · {s:0.0} s" : "完成",
        StepState.Failed => "出错",
        StepState.Skipped => "已跳过",
        _ => "",
    };

    public string ToolTip => State switch
    {
        StepState.Running => "正在执行",
        StepState.Failed => "这一步出了问题，看下面的日志",
        StepState.Skipped => "这次运行不需要这一步",
        _ => Name,
    };
}

/// <summary>
/// 自绘的横向步骤条：圆点 + 名称 + 用时，中间用线连起来。
/// 正在跑的那一步圆圈里有转圈的弧线；跑完是对勾；出错是叉；用不上的是一横。
/// </summary>
public sealed class StepBar : FrameworkElement
{
    public static readonly DependencyProperty StepsProperty = DependencyProperty.Register(
        nameof(Steps), typeof(IReadOnlyList<StepVm>), typeof(StepBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<StepVm>? Steps
    {
        get => (IReadOnlyList<StepVm>?)GetValue(StepsProperty);
        set => SetValue(StepsProperty, value);
    }

    private bool _rendering;
    private double _angle;

    public StepBar()
    {
        Height = 58;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    /// <summary>步骤状态变了之后调一下，重画。</summary>
    public void Refresh() => InvalidateVisual();

    private Brush BrushOf(string key)
    {
        var b = TryFindResource(key) as Brush;
        return b ?? Brushes.Transparent;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var steps = Steps;
        if (steps is null || steps.Count == 0 || ActualWidth <= 0) return;

        double cell = ActualWidth / steps.Count;
        const double d = 22;            // 圆点直径
        const double lead = 11;         // 圆点离格子左边的距离
        const double gap = 9;           // 圆点到文字的距离
        const double connectorGap = 8;
        const double textInset = lead + d + gap;
        bool compact = cell < 120;
        double cy = compact ? 12 : 27;
        double textTop = compact ? cy + d / 2 + 1 : cy - 16;
        double maxText = Math.Max(1, cell - (compact ? 8 : textInset + 4));
        var uiFont = (FontFamily)FindResource("UiFont");

        var divider = BrushOf("DividerBrush");
        var accent = BrushOf("AccentBrush");
        var success = BrushOf("SuccessBrush");
        var danger = BrushOf("DangerBrush");
        var primary = BrushOf("TextPrimaryBrush");
        var secondary = BrushOf("TextSecondaryBrush");
        var tertiary = BrushOf("TextTertiaryBrush");
        var onAccent = BrushOf("TextOnAccentBrush");

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Text(string s, double size, Brush brush, FontWeight? weight = null)
        {
            var typeface = new Typeface(uiFont, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal);
            return new FormattedText(s, CultureInfo.GetCultureInfo("zh-CN"), FlowDirection.LeftToRight, typeface, size, brush, dpi);
        }

        FormattedText Label(string s, double size, Brush brush, FontWeight? weight = null)
        {
            var label = Text(s, size, brush, weight);
            label.MaxTextWidth = maxText;
            label.MaxLineCount = 1;
            label.Trimming = TextTrimming.CharacterEllipsis;
            return label;
        }

        bool anyRunning = false;
        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            anyRunning |= step.State == StepState.Running;

            double cellLeft = i * cell;
            var center = new Point(cellLeft + (compact ? cell / 2 : lead + d / 2), cy);
            double textX = cellLeft + textInset;
            var titleBrush = step.State switch
            {
                StepState.Failed => danger,
                StepState.Skipped => tertiary,
                StepState.Pending => secondary,
                _ => primary,
            };
            var weight = step.State is StepState.Running or StepState.Failed ? FontWeights.SemiBold : FontWeights.Normal;
            var title = Label(step.Name, 13, titleBrush, weight);
            var detailBrush = step.State switch
            {
                StepState.Failed => danger,
                StepState.Running => accent,
                StepState.Done => success,
                _ => tertiary,
            };
            var detail = step.State == StepState.Pending ? null : Label(step.Detail, 11.5, detailBrush);

            // 窄栏的文字排在圆点下方，连线从圆点右侧开始。
            // 宽栏的连线从两行文字的右边开始。
            if (i < steps.Count - 1)
            {
                double lineStart = (compact ? center.X + d / 2 : textX + Math.Max(title.Width, detail?.Width ?? 0)) + connectorGap;
                double lineEnd = center.X + cell - d / 2 - connectorGap;
                var lineBrush = step.State == StepState.Done ? accent : divider;
                var pen = new Pen(lineBrush, 1) { DashStyle = step.State == StepState.Skipped ? DashStyles.Dash : DashStyles.Solid };
                pen.Freeze();
                if (lineEnd > lineStart) dc.DrawLine(pen, new Point(lineStart, cy), new Point(lineEnd, cy));
            }

            // 圆点
            var outline = new Pen(step.State == StepState.Running ? accent : divider, 1.2);
            outline.Freeze();
            switch (step.State)
            {
                case StepState.Pending:
                    dc.DrawEllipse(null, outline, center, d / 2, d / 2);
                    var number = Text((i + 1).ToString(), 11, tertiary);
                    dc.DrawText(number, new Point(center.X - number.Width / 2, center.Y - number.Height / 2));
                    break;
                case StepState.Skipped:
                    dc.DrawEllipse(null, new Pen(tertiary, 1) { DashStyle = DashStyles.Dash }, center, d / 2, d / 2);
                    var dash = new Pen(tertiary, 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                    dash.Freeze();
                    dc.DrawLine(dash, new Point(center.X - 3.5, center.Y), new Point(center.X + 3.5, center.Y));
                    break;
                case StepState.Running:
                    var ring = new Pen(accent, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                    ring.Freeze();
                    var faint = new SolidColorBrush(((SolidColorBrush)accent).Color) { Opacity = 0.2 };
                    faint.Freeze();
                    dc.DrawEllipse(null, new Pen(faint, 1.2), center, d / 2, d / 2);
                    dc.DrawGeometry(null, ring, Arc(center, d / 2 - 1, _angle, 110));
                    break;
                case StepState.Done:
                    dc.DrawEllipse(success, null, center, d / 2, d / 2);
                    DrawCheck(dc, center, onAccent);
                    break;
                case StepState.Failed:
                    dc.DrawEllipse(danger, null, center, d / 2, d / 2);
                    DrawCross(dc, center, onAccent);
                    break;
            }

            double LabelX(FormattedText label) => compact ? center.X - label.Width / 2 : textX;
            dc.DrawText(title, new Point(LabelX(title), textTop));
            if (detail is not null)
                dc.DrawText(detail, new Point(LabelX(detail), textTop + 17.5));
        }
        SetRendering(anyRunning);
    }

    /// <summary>圆上的一段弧，用来画转圈。</summary>
    private static Geometry Arc(Point center, double radius, double startAngle, double sweep)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(OnCircle(center, radius, startAngle), false, false);
            ctx.ArcTo(OnCircle(center, radius, startAngle + sweep), new Size(radius, radius), 0,
                sweep > 180, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static Point OnCircle(Point center, double radius, double degrees)
    {
        var rad = degrees * Math.PI / 180;
        return new Point(center.X + radius * Math.Cos(rad), center.Y + radius * Math.Sin(rad));
    }

    private static void DrawCheck(DrawingContext dc, Point c, Brush brush)
    {
        var pen = new Pen(brush, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawLine(pen, new Point(c.X - 3.7, c.Y + 0.2), new Point(c.X - 1.1, c.Y + 2.8));
        dc.DrawLine(pen, new Point(c.X - 1.1, c.Y + 2.8), new Point(c.X + 4.0, c.Y - 3.0));
    }

    private static void DrawCross(DrawingContext dc, Point c, Brush brush)
    {
        var pen = new Pen(brush, 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        dc.DrawLine(pen, new Point(c.X - 2.8, c.Y - 2.8), new Point(c.X + 2.8, c.Y + 2.8));
        dc.DrawLine(pen, new Point(c.X + 2.8, c.Y - 2.8), new Point(c.X - 2.8, c.Y + 2.8));
    }

    /// <summary>只有正在跑的时候才挂在 CompositionTarget 上转圈，平时不占 CPU。</summary>
    private void SetRendering(bool needed)
    {
        if (needed == _rendering) return;
        _rendering = needed;
        if (needed) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime;
        _angle = (t.TotalMilliseconds / 6.0) % 360;
        InvalidateVisual();
    }
}
