using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TrayWisp.Core.Output;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Tray;

namespace TrayWisp.Desktop.Ui;

// The built-in icons: simple shapes drawn for TrayWisp, in a 16 x 16 grid. Outlines are stroked and solids are filled, both in the
// label's colour. None of them is the diamond of TrayWisp's own controls. Constants only: nothing here comes from a plugin.
internal static class BarIcons
{
    public const double Grid = 16;

    private static readonly FrozenDictionary<OutputIcon, (Geometry Outline, Geometry? Solid)> Shapes = new Dictionary<OutputIcon, (Geometry, Geometry?)>
    {
        [OutputIcon.Cpu] = Shape("M 4,4 H 12 V 12 H 4 Z M 6.5,6.5 H 9.5 V 9.5 H 6.5 Z M 6,1.5 V 4 M 10,1.5 V 4 M 6,12 V 14.5 M 10,12 V 14.5 M 1.5,6 H 4 M 1.5,10 H 4 M 12,6 H 14.5 M 12,10 H 14.5"),
        [OutputIcon.Memory] = Shape("M 1.5,4.5 H 14.5 V 11 H 1.5 Z M 4.5,6.5 V 9 M 8,6.5 V 9 M 11.5,6.5 V 9 M 3,11 V 13 M 6.5,11 V 13 M 9.5,11 V 13 M 13,11 V 13"),
        [OutputIcon.Battery] = Shape("M 1.5,5 H 12.5 V 11 H 1.5 Z M 14.5,7 V 9", "M 3.5,7 H 8 V 9 H 3.5 Z"),
        [OutputIcon.Charging] = Shape("M 1.5,5 H 12.5 V 11 H 1.5 Z M 14.5,7 V 9", "M 7.8,5.6 L 4.6,8.6 H 6.6 L 6.2,10.4 L 9.4,7.4 H 7.4 Z"),
        [OutputIcon.Clock] = Shape("M 8,1.5 A 6.5,6.5 0 0 1 8,14.5 A 6.5,6.5 0 0 1 8,1.5 Z M 8,4.5 V 8 L 10.5,9.5"),
        [OutputIcon.Calendar] = Shape("M 2,3.5 H 14 V 14 H 2 Z M 2,6.8 H 14 M 5,1.5 V 4.5 M 11,1.5 V 4.5", "M 4.5,9 H 6.5 V 11 H 4.5 Z M 9.5,9 H 11.5 V 11 H 9.5 Z"),
        [OutputIcon.Network] = Shape("M 6,1.5 H 10 V 5 H 6 Z M 1.5,11 H 5.5 V 14.5 H 1.5 Z M 10.5,11 H 14.5 V 14.5 H 10.5 Z M 8,5 V 8 M 3.5,11 V 8 H 12.5 V 11"),
        [OutputIcon.Wifi] = Shape("M 1.5,6.5 A 9.2,9.2 0 0 1 14.5,6.5 M 3.8,9 A 6,6 0 0 1 12.2,9 M 6,11.3 A 3,3 0 0 1 10,11.3", "M 7,13 H 9 V 14.6 H 7 Z"),
        [OutputIcon.Disk] = Shape("M 1.5,3.5 H 14.5 V 12.5 H 1.5 Z M 1.5,9 H 14.5", "M 11,10 H 13 V 11.5 H 11 Z"),
        [OutputIcon.Temperature] = Shape("M 6,9 V 3.5 A 2,2 0 0 1 10,3.5 V 9 A 3.2,3.2 0 1 1 6,9 Z", "M 7.3,6 H 8.7 V 12 H 7.3 Z"),
        [OutputIcon.Activity] = Shape("M 1,8.5 H 4.5 L 6.5,3 L 9.5,13 L 11.5,8.5 H 15"),
        [OutputIcon.Notification] = Shape("M 3,11.5 C 4.5,10 4.5,8.5 4.5,6.5 A 3.5,3.5 0 0 1 11.5,6.5 C 11.5,8.5 11.5,10 13,11.5 Z M 6.5,14 H 9.5 M 8,1.5 V 3"),
        [OutputIcon.Warning] = Shape("M 8,2 L 14.5,13.5 H 1.5 Z M 8,6 V 9.5", "M 7.3,10.8 H 8.7 V 12.2 H 7.3 Z"),
        [OutputIcon.Check] = Shape("M 2.5,8.5 L 6.5,12.5 L 13.5,4"),
    }.ToFrozenDictionary();

    public static (Geometry Outline, Geometry? Solid) Get(OutputIcon icon) => Shapes[icon];

    private static (Geometry, Geometry?) Shape(string outline, string? solid = null) => (Geometry.Parse(outline), solid is null ? null : Geometry.Parse(solid));
}

// What a title segment shows: its label, with the icon before and the value after it. One element, whose decorations are one
// drawing without elements of their own: they take no input (the segment's button does) and cannot be told apart by it.
// Decorations are given up before the label is trimmed (StatusBarDecorationPolicy).
internal sealed class BarSegmentContent : FrameworkElement
{
    // The colours of the label and of the bar's background, which a badge is drawn with the other way round.
    public static readonly DependencyProperty InkProperty = DependencyProperty.Register(
        nameof(Ink), typeof(Brush), typeof(BarSegmentContent), new PropertyMetadata(Brushes.White, static (element, _) => ((BarSegmentContent)element).Redraw()));

    public static readonly DependencyProperty PaperProperty = DependencyProperty.Register(
        nameof(Paper), typeof(Brush), typeof(BarSegmentContent), new PropertyMetadata(Brushes.Black, static (element, _) => ((BarSegmentContent)element).Redraw()));

    private const double BadgeFontSize = 11;
    private const double BadgePadding = 4;

    private readonly TextBlock _text;
    private readonly Action _remeasure;
    private readonly DrawingVisual _drawing = new();
    private OutputVisual? _visual;
    private FontFamily? _font;
    private double _label;
    private double _height;
    private double _value;

    // Remeasure asks whoever lays the bar out for a pass: the natural widths of this element may have changed, which its parents
    // would not notice when its desired size stays the same.
    public BarSegmentContent(TextBlock text, Action remeasure)
    {
        _text = text;
        _remeasure = remeasure;
        ClipToBounds = true;
        AddLogicalChild(text);
        AddVisualChild(text);
        AddVisualChild(_drawing);
        SetResourceReference(PaperProperty, "Bar.Background");
    }

    public Brush? Ink
    {
        get => (Brush?)GetValue(InkProperty);
        set => SetValue(InkProperty, value);
    }

    public Brush? Paper
    {
        get => (Brush?)GetValue(PaperProperty);
        set => SetValue(PaperProperty, value);
    }

    // The label's whole width.
    public double MeasuredLabel => _label;

    // What the decorations took of the width it was measured with last.
    public double MeasuredIcon { get; private set; }

    public double MeasuredValue { get; private set; }

    // For tests.
    internal OutputVisual? Visual => _visual;

    internal StatusBarDecorations Shown { get; private set; }

    internal DrawingGroup? Drawing => VisualTreeHelper.GetDrawing(_drawing);

    internal int Drawings { get; private set; }

    protected override int VisualChildrenCount => 2;

    protected override System.Collections.IEnumerator LogicalChildren => new[] { _text }.GetEnumerator();

    private double IconWidth => _visual?.Icon is null ? 0 : StatusBarDecorationPolicy.IconSize + StatusBarDecorationPolicy.Gap;

    public void Apply(OutputVisual? visual, FontFamily font)
    {
        if (OutputVisual.LookSame(_visual, visual) && ReferenceEquals(_font, font))
        {
            return;
        }

        (double icon, double value) = (IconWidth, _value);
        _visual = visual;
        _font = font;
        _value = ValueWidth();

        // Each on its own: an icon and a badge can be as wide together as a progress indicator is alone, and need another place.
        if (icon == IconWidth && value == _value)
        {
            Redraw();
        }
        else
        {
            Recompose();
        }
    }

    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _text,
        1 => _drawing,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    protected override Size MeasureOverride(Size availableSize)
    {
        _height = availableSize.Height;
        _text.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        _label = _text.DesiredSize.Width;
        StatusBarDecorations shown = Fit(availableSize.Width);
        double decorations = Decorations(shown);
        MeasuredIcon = shown.Icon ? IconWidth : 0;
        MeasuredValue = shown.Value ? _value : 0;
        if (!double.IsInfinity(availableSize.Width))
        {
            _text.Measure(new Size(Math.Max(0, availableSize.Width - decorations), availableSize.Height));
        }

        double height = decorations > 0 ? Math.Max(_text.DesiredSize.Height, StatusBarDecorationPolicy.IconSize) : _text.DesiredSize.Height;
        return new Size(Math.Min(availableSize.Width, _text.DesiredSize.Width + decorations), Math.Min(availableSize.Height, height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Decided again from the final width: what is drawn never depends on an earlier pass.
        StatusBarDecorations shown = Fit(finalSize.Width);
        double icon = shown.Icon ? IconWidth : 0;
        _text.Arrange(new Rect(icon, 0, Math.Max(0, finalSize.Width - Decorations(shown)), finalSize.Height));
        Shown = shown;
        Draw(finalSize);
        return finalSize;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _value = ValueWidth();
        Recompose();
    }

    // Other widths: nothing is drawn until the layout decided about them. What was drawn is gone at once, also from a hidden window,
    // which may get no layout, and nothing is drawn in a place that was made for something else.
    private void Recompose()
    {
        Shown = default;
        Draw(RenderSize);
        InvalidateMeasure();
        _remeasure();
    }

    private StatusBarDecorations Fit(double width) => _visual is null ? default : StatusBarDecorationPolicy.Fit(width, _height, _label, IconWidth, _value);

    private double Decorations(StatusBarDecorations shown) => (shown.Icon ? IconWidth : 0) + (shown.Value ? _value : 0);

    private double ValueWidth() => _visual switch
    {
        { Progress: not null } => StatusBarDecorationPolicy.Gap + StatusBarDecorationPolicy.ProgressWidth,
        { Badge: not null } => StatusBarDecorationPolicy.Gap + BadgeWidth(Badge(Brushes.Black)),
        { Sparkline.IsEmpty: false } => StatusBarDecorationPolicy.Gap + StatusBarDecorationPolicy.SparklineWidth,
        _ => 0,
    };

    private void Redraw()
    {
        if (IsArrangeValid)
        {
            Draw(RenderSize);
        }
        else
        {
            InvalidateArrange();
        }
    }

    // Replaces the drawing. No element, no layout and no animation.
    private void Draw(Size size)
    {
        Drawings++;
        using DrawingContext context = _drawing.RenderOpen();
        if (_visual is not { } visual || Ink is not { } ink)
        {
            return;
        }

        double middle = size.Height / 2;
        if (Shown.Icon && visual.Icon is { } icon)
        {
            DrawIcon(context, icon, middle - (StatusBarDecorationPolicy.IconSize / 2), ink);
        }

        if (!Shown.Value)
        {
            return;
        }

        double width = _value - StatusBarDecorationPolicy.Gap;
        double left = size.Width - width;
        if (visual.Progress is { } progress)
        {
            DrawProgress(context, new Rect(left, middle - (StatusBarDecorationPolicy.ProgressHeight / 2), width, StatusBarDecorationPolicy.ProgressHeight), progress, ink);
        }
        else if (visual.Badge is not null)
        {
            var frame = new Rect(left, middle - (StatusBarDecorationPolicy.IconSize / 2), width, StatusBarDecorationPolicy.IconSize);
            FormattedText text = Badge(Paper ?? Brushes.Transparent);
            context.DrawRoundedRectangle(ink, null, frame, 3, 3);
            context.PushClip(new RectangleGeometry(frame));
            context.DrawText(text, new Point(left + BadgePadding, middle - (text.Height / 2)));
            context.Pop();
        }
        else
        {
            DrawSparkline(context, new Rect(left, middle - (StatusBarDecorationPolicy.IconSize / 2), width, StatusBarDecorationPolicy.IconSize), visual.Sparkline, ink);
        }
    }

    private static void DrawIcon(DrawingContext context, OutputIcon icon, double top, Brush ink)
    {
        (Geometry outline, Geometry? solid) = BarIcons.Get(icon);
        double scale = StatusBarDecorationPolicy.IconSize / BarIcons.Grid;
        context.PushTransform(new MatrixTransform(scale, 0, 0, scale, 0, top));
        context.DrawGeometry(null, Pen(ink, 1.5), outline);
        if (solid is not null)
        {
            context.DrawGeometry(ink, null, solid);
        }

        context.Pop();
    }

    // An outline with a filled part: 0 and 100 percent differ in every theme, also where there is only one colour.
    private static void DrawProgress(DrawingContext context, Rect frame, double progress, Brush ink)
    {
        context.DrawRectangle(null, Pen(ink, 1), new Rect(frame.X + 0.5, frame.Y + 0.5, frame.Width - 1, frame.Height - 1));
        double filled = frame.Width * progress / OutputVisual.MaxValue;
        if (filled > 0)
        {
            context.DrawRectangle(ink, null, new Rect(frame.X, frame.Y, filled, frame.Height));
        }
    }

    // One line through all samples, on the documented scale from 0 to 100 (never the samples' own range).
    private static void DrawSparkline(DrawingContext context, Rect frame, ImmutableArray<double> samples, Brush ink)
    {
        const double Inset = 1;
        double step = (frame.Width - (2 * Inset)) / (samples.Length - 1);
        double height = frame.Height - (2 * Inset);
        Point At(int index) => new(frame.X + Inset + (index * step), frame.Bottom - Inset - (height * samples[index] / OutputVisual.MaxValue));
        var line = new StreamGeometry();
        using (StreamGeometryContext path = line.Open())
        {
            path.BeginFigure(At(0), isFilled: false, isClosed: false);
            for (int i = 1; i < samples.Length; i++)
            {
                path.LineTo(At(i), isStroked: true, isSmoothJoin: true);
            }
        }

        line.Freeze();
        context.DrawGeometry(null, Pen(ink, 1.25), line);
    }

    private static Pen Pen(Brush ink, double thickness) => new(ink, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };

    private FormattedText Badge(Brush brush) => new(
        DisplayText.Label(_visual?.Badge),
        CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight,
        new Typeface(_font ?? SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
        BadgeFontSize,
        brush,
        VisualTreeHelper.GetDpi(this).PixelsPerDip)
    {
        MaxLineCount = 1,
        MaxTextWidth = StatusBarDecorationPolicy.MaxBadgeWidth - (2 * BadgePadding),
        Trimming = TextTrimming.CharacterEllipsis,
    };

    private static double BadgeWidth(FormattedText text) =>
        Math.Min(StatusBarDecorationPolicy.MaxBadgeWidth, Math.Ceiling(Math.Max(text.WidthIncludingTrailingWhitespace, StatusBarDecorationPolicy.IconSize - (2 * BadgePadding))) + (2 * BadgePadding));
}
