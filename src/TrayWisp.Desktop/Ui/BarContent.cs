using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.StatusBar;

namespace TrayWisp.Desktop.Ui;

// Installed font families by name. A family is only ever taken from this table, so no text is interpreted as a font reference
// (a file, URI or composite name).
internal sealed class InstalledFonts
{
    // Most families that can be chosen.
    public const int MaxFamilies = 4096;

    private readonly Dictionary<string, FontFamily> _families = new(StringComparer.OrdinalIgnoreCase);

    public InstalledFonts()
    {
        foreach (FontFamily family in Fonts.SystemFontFamilies)
        {
            if (_families.Count < MaxFamilies && StatusBarAppearance.IsValidFontFamily(family.Source))
            {
                _families.TryAdd(family.Source, family);
            }
        }

        Names = [.. _families.Keys.Order(StringComparer.OrdinalIgnoreCase)];
    }

    public ImmutableArray<string> Names { get; }

    public FontFamily? Find(string name) => _families.GetValueOrDefault(name);
}

// What a bar shows, as WPF elements: the bar window's content, and the settings window's preview. It keeps its elements and
// changes only what differs; the segment an element belongs to is always replaced, so that it never keeps an older binding.
// Nothing here is focusable: a bar window is never activated.
internal sealed class BarContent : Border
{
    private static readonly FontFamily DefaultFont = new("Segoe UI");

    private readonly Func<string, FontFamily?> _fonts;
    private readonly BarPanel _panel;

    public BarContent(Func<string, FontFamily?> fonts)
    {
        _fonts = fonts;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/TrayWisp.Desktop;component/Ui/StatusBarStyles.xaml", UriKind.Relative) });
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        ClipToBounds = true;
        FlowDirection = FlowDirection.LeftToRight;
        _panel = new BarPanel(this);
        Child = _panel;
        AutomationProperties.SetName(this, "TrayWisp status bar");
    }

    public event Action<BarInput>? Input;

    internal BarPanel Panel => _panel;

    internal BarStyle? Look { get; private set; }

    // For tests: how many elements were created so far.
    internal int Created { get; set; }

    public void Apply(BarView view, BarStyle style)
    {
        if (Look != style)
        {
            ApplyStyle(style);
        }

        _panel.Apply(view);
    }

    public UIElement? Anchor(BarAnchor anchor) => anchor.Kind switch
    {
        BarAnchorKind.Host => _panel.Host,
        BarAnchorKind.Overflow => _panel.Overflow,
        _ => anchor.Plugin is { } id ? _panel.Find(id) : null,
    };

    internal FontFamily Font(string? name) => (name is null ? null : _fonts(name)) ?? _fonts(Look?.FontFamily ?? StatusBarAppearance.DefaultFontFamily) ?? DefaultFont;

    internal void Raise(BarInput input) => Input?.Invoke(input);

    // As Border does, except for the padding: that is the panel's, which gives it up where its controls need the room. Border would
    // keep it and push them out of a narrow bar.
    protected override Size MeasureOverride(Size constraint)
    {
        double border = 2 * BorderThickness.Left;
        _panel.Measure(new Size(Math.Max(0, constraint.Width - border), Math.Max(0, constraint.Height - border)));
        return new Size(_panel.DesiredSize.Width + border, _panel.DesiredSize.Height + border);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double border = BorderThickness.Left;
        _panel.Arrange(new Rect(border, border, Math.Max(0, finalSize.Width - (2 * border)), Math.Max(0, finalSize.Height - (2 * border))));
        return finalSize;
    }

    internal static SolidColorBrush Brush(OutputColor color, double opacity = 1)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(opacity * 255, MidpointRounding.AwayFromZero), color.Red, color.Green, color.Blue));
        brush.Freeze();
        return brush;
    }

    private void ApplyStyle(BarStyle style)
    {
        Look = style;

        // The background alone is transparent; the text on it is not.
        Background = Brush(style.Background, style.BackgroundOpacity);
        CornerRadius = new CornerRadius(style.CornerRadius);
        Padding = new Thickness(style.Padding, 0, style.Padding, 0);
        BorderBrush = Brush(style.Foreground);
        BorderThickness = new Thickness(style.IsHighContrast ? 1 : 0);
        Resources["Bar.Background"] = Brush(style.Background);
        Resources["Bar.Foreground"] = Brush(style.Foreground);
        Resources["Bar.Muted"] = Brush(style.Muted);
        Resources["Bar.Accent"] = Brush(style.Accent);
        Resources["Bar.Separator"] = Brush(style.Separator);
        Resources["Bar.Hover"] = Brush(style.Hover);
        Resources["Bar.Pressed"] = Brush(style.Pressed);
        _panel.ApplyStyle();
    }
}

// The three groups between TrayWisp's own control and the overflow control, arranged by StatusBarLayoutPolicy from natural widths,
// which do not depend on the arrangement: no layout pass causes another one.
internal sealed class BarPanel : Panel
{
    // The space beside the glyph of TrayWisp's own controls, at their natural width, and above and below them.
    private const double ControlPadding = 7;
    private const double ControlMargin = 3;

    private readonly BarContent _content;
    private readonly Dictionary<PluginId, BarWidget> _widgets = [];
    private ImmutableArray<BarWidget> _left = [];
    private ImmutableArray<BarWidget> _center = [];
    private ImmutableArray<BarWidget> _right = [];
    private StatusBarArrangement? _arrangement;
    private double _hostWidth;
    private double _overflowWidth;

    public BarPanel(BarContent content)
    {
        _content = content;
        var diamond = new Path { Data = Geometry.Parse("M 6,0 L 12,6 L 6,12 L 0,6 Z"), Width = 12, Height = 12, Stretch = Stretch.None };
        diamond.SetResourceReference(Shape.FillProperty, "Bar.Accent");
        Host = Control("TrayWisp menu", diamond);
        Host.Click += (_, _) => RaiseHost();
        Host.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            RaiseHost();
        };
        Overflow = Control("Widgets that do not fit", new TextBlock { Text = "»" });
        Overflow.Click += (_, _) => RaiseOverflow();
        Overflow.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            RaiseOverflow();
        };
    }

    public Button Host { get; }

    public Button Overflow { get; }

    // The widgets not shown in this window, in layout order.
    public ImmutableArray<PluginId> Collapsed { get; private set; } = [];

    public StatusBarArrangement? Arrangement => _arrangement;

    internal IEnumerable<BarWidget> Widgets => _left.Concat(_center).Concat(_right);

    public BarWidget? Find(PluginId id) => _widgets.GetValueOrDefault(id);

    public void Apply(BarView view)
    {
        HashSet<PluginId> wanted = [.. view.All.Select(widget => widget.Id)];
        foreach (PluginId gone in _widgets.Keys.Where(id => !wanted.Contains(id)).ToList())
        {
            BarWidget widget = _widgets[gone];
            _widgets.Remove(gone);
            widget.Release();
            InternalChildren.Remove(widget);
            InternalChildren.Remove(widget.Separator);
        }

        ImmutableArray<BarWidget> left = Group(view.Left);
        ImmutableArray<BarWidget> center = Group(view.Center);
        ImmutableArray<BarWidget> right = Group(view.Right);
        if (!left.SequenceEqual(_left) || !center.SequenceEqual(_center) || !right.SequenceEqual(_right))
        {
            _left = left;
            _center = center;
            _right = right;
            InvalidateMeasure();
        }

        BarToolTip.Set(Host, view.HostToolTip);
    }

    public void ApplyStyle()
    {
        foreach (BarWidget widget in _widgets.Values)
        {
            widget.ApplyStyle();
        }

        var overflow = (TextBlock)Overflow.Content;
        overflow.FontSize = _content.Look!.FontSize;
        overflow.FontFamily = _content.Font(null);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var free = new Size(double.PositiveInfinity, availableSize.Height);
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(free);
        }

        _hostWidth = Host.DesiredSize.Width + (2 * ControlPadding);
        _overflowWidth = Overflow.DesiredSize.Width + (2 * ControlPadding);
        double width = double.IsInfinity(availableSize.Width) ? TotalWidth() : availableSize.Width;

        // Trimmed to what each one gets. Natural widths are read before, so they do not change with it.
        _arrangement = Arrange(new Size(width, availableSize.Height));
        MeasureAt(_left, _arrangement.Left, availableSize.Height);
        MeasureAt(_center, _arrangement.Center, availableSize.Height);
        MeasureAt(_right, _arrangement.Right, availableSize.Height);
        return new Size(width, double.IsInfinity(availableSize.Height) ? _content.Look?.Height ?? 0 : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        StatusBarArrangement arrangement = Arrange(finalSize);
        _arrangement = arrangement;
        double margin = Math.Clamp((finalSize.Height - StatusBarLayoutPolicy.MinHostSize) / 2, 0, ControlMargin);
        Put(Host, arrangement.Host, finalSize.Height, margin);
        Put(Overflow, arrangement.Overflow, finalSize.Height, margin);
        var collapsed = ImmutableArray.CreateBuilder<PluginId>();
        ArrangeGroup(_left, arrangement.Left, finalSize.Height, collapsed);
        ArrangeGroup(_center, arrangement.Center, finalSize.Height, collapsed);
        ArrangeGroup(_right, arrangement.Right, finalSize.Height, collapsed);
        if (!collapsed.SequenceEqual(Collapsed))
        {
            Collapsed = collapsed.ToImmutable();
            BarToolTip.Set(Overflow, $"TrayWisp: {Collapsed.Length} widget(s) do not fit");
        }

        return finalSize;
    }

    private double TotalWidth()
    {
        double spacing = _content.Look?.Spacing ?? 0;
        return _hostWidth + Widgets.Sum(widget => widget.NaturalWidth + spacing) + (2 * (_content.Look?.Padding ?? 0));
    }

    // Decorations get only what the labels leave, so they never collapse or trim a widget.
    private StatusBarArrangement Arrange(Size size)
    {
        double spacing = _content.Look?.Spacing ?? 0;
        double padding = _content.Look?.Padding ?? 0;
        ImmutableArray<StatusBarNaturalWidths> natural = [.. Widgets.Select(widget => widget.Natural)];
        double available = size.Width - _hostWidth - (2 * StatusBarLayoutPolicy.Padding(size.Width, padding, _hostWidth)) - (natural.Length * spacing);
        ImmutableArray<double> widths = StatusBarDecorationPolicy.Widths(natural, available);
        return StatusBarLayoutPolicy.Arrange(
            new StatusBarLayoutRequest(size.Width, _hostWidth, _overflowWidth, spacing, widths[.._left.Length], widths[_left.Length..^_right.Length], widths[^_right.Length..])
            {
                Padding = padding,
                Height = size.Height,
            });
    }

    // Assistive technology can invoke a control that is not shown; like the mouse, it then does nothing.
    private void RaiseHost()
    {
        if (Host.IsHitTestVisible)
        {
            _content.Raise(new BarHostInput());
        }
    }

    private void RaiseOverflow()
    {
        if (Overflow.IsHitTestVisible)
        {
            _content.Raise(new BarOverflowInput(Collapsed));
        }
    }

    private static void MeasureAt(ImmutableArray<BarWidget> widgets, ImmutableArray<StatusBarSlot> slots, double height)
    {
        for (int i = 0; i < widgets.Length; i++)
        {
            widgets[i].Measure(new Size(slots[i].Width, height));
        }
    }

    private void ArrangeGroup(ImmutableArray<BarWidget> widgets, ImmutableArray<StatusBarSlot> slots, double height, ImmutableArray<PluginId>.Builder collapsed)
    {
        bool separators = _content.Look?.ShowSeparators ?? false;
        double spacing = _content.Look?.Spacing ?? 0;
        for (int i = 0; i < widgets.Length; i++)
        {
            StatusBarSlot slot = slots[i];
            Put(widgets[i], slot, height);
            bool line = separators && spacing >= 2 && i > 0 && slot.IsShown && slots[i - 1].IsShown;
            widgets[i].Separator.Arrange(line ? new Rect(Math.Floor(slot.X - (spacing / 2)), height / 4, 1, height / 2) : default);
            if (!slot.IsShown)
            {
                collapsed.Add(widgets[i].Id);
            }
        }
    }

    // What is not shown has no size and takes no input.
    private static void Put(UIElement element, StatusBarSlot slot, double height, double margin = 0)
    {
        element.Arrange(slot.IsShown ? new Rect(slot.X, margin, slot.Width, height - (2 * margin)) : default);
        element.IsHitTestVisible = slot.IsShown;
    }

    private ImmutableArray<BarWidget> Group(ImmutableArray<BarWidgetView> views)
    {
        var widgets = ImmutableArray.CreateBuilder<BarWidget>(views.Length);
        foreach (BarWidgetView view in views)
        {
            if (!_widgets.TryGetValue(view.Id, out BarWidget? widget))
            {
                widget = new BarWidget(_content, view.Id);
                _widgets.Add(view.Id, widget);
                InternalChildren.Add(widget.Separator);
                InternalChildren.Add(widget);
                _content.Created++;
            }

            widget.Apply(view);
            widgets.Add(widget);
        }

        return widgets.MoveToImmutable();
    }

    private Button Control(string name, object content)
    {
        var button = new Button { Content = content, ClipToBounds = true };
        button.SetResourceReference(StyleProperty, "Bar.Host");
        AutomationProperties.SetName(button, name);
        InternalChildren.Add(button);
        return button;
    }
}

// One widget: its title segments, or a placeholder.
internal sealed class BarWidget : Panel
{
    private const double SegmentSpacing = 2;

    private readonly BarContent _content;
    private readonly List<BarSegmentButton> _segments = [];
    private BarWidgetView? _view;

    public BarWidget(BarContent content, PluginId id)
    {
        _content = content;
        Id = id;
        ClipToBounds = true;

        // The gaps between segments belong to the widget too.
        Background = Brushes.Transparent;
        Separator = new Rectangle { IsHitTestVisible = false };
        Separator.SetResourceReference(Shape.FillProperty, "Bar.Separator");
        MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (IsHitTestVisible)
            {
                _content.Raise(new BarWidgetInput(Id, null, WantsMenu: true));
            }
        };
    }

    public PluginId Id { get; }

    public Rectangle Separator { get; }

    // What the widget would take if there were room for everything: independent of what it is given.
    public double NaturalWidth => Natural.Full;

    public StatusBarNaturalWidths Natural => new(Total(static segment => segment.Natural.Label), Total(static segment => segment.Natural.Icon), Total(static segment => segment.Natural.Full));

    internal IReadOnlyList<BarSegmentButton> Segments => _segments;

    public void Apply(BarWidgetView view)
    {
        _view = view;
        int count = Math.Max(1, view.Segments.Length);
        while (_segments.Count > count)
        {
            BarSegmentButton last = _segments[^1];
            _segments.RemoveAt(_segments.Count - 1);
            last.Release();
            InternalChildren.Remove(last);
            _content.Panel.InvalidateMeasure();
        }

        while (_segments.Count < count)
        {
            var segment = new BarSegmentButton(_content, this);
            _segments.Add(segment);
            InternalChildren.Add(segment);
            _content.Created++;
            _content.Panel.InvalidateMeasure();
        }

        for (int i = 0; i < count; i++)
        {
            _segments[i].Apply(view, i < view.Segments.Length ? view.Segments[i] : null);
        }

        AutomationProperties.SetName(this, view.AutomationName);
    }

    public void ApplyStyle()
    {
        if (_view is { } view)
        {
            Apply(view);
        }
    }

    // Removed: nothing it showed can be activated any more.
    public void Release()
    {
        foreach (BarSegmentButton segment in _segments)
        {
            segment.Release();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsInfinity(availableSize.Width))
        {
            foreach (BarSegmentButton segment in _segments)
            {
                segment.MeasureNatural(availableSize.Height);
            }

            return new Size(NaturalWidth, _segments.Max(segment => segment.DesiredSize.Height));
        }

        ImmutableArray<double> widths = Widths(availableSize.Width);
        for (int i = 0; i < _segments.Count; i++)
        {
            _segments[i].Measure(new Size(widths[i], availableSize.Height));
        }

        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        ImmutableArray<double> widths = Widths(finalSize.Width);
        double x = 0;
        for (int i = 0; i < _segments.Count; i++)
        {
            bool shown = widths[i] > 0 && finalSize.Width > 0;
            _segments[i].Arrange(shown ? new Rect(x, 0, widths[i], finalSize.Height) : default);
            _segments[i].IsHitTestVisible = shown;
            x += shown ? widths[i] + SegmentSpacing : 0;
        }

        return finalSize;
    }

    private ImmutableArray<double> Widths(double available) => StatusBarLayoutPolicy.Distribute(
        StatusBarDecorationPolicy.Widths([.. _segments.Select(segment => segment.Natural)], available - (SegmentSpacing * Math.Max(0, _segments.Count - 1))),
        SegmentSpacing,
        available);

    private double Total(Func<BarSegmentButton, double> natural) =>
        Math.Min(StatusBarLayoutPolicy.MaxWidgetWidth, _segments.Sum(natural) + (SegmentSpacing * Math.Max(0, _segments.Count - 1)));
}

// One title, or a widget's placeholder. A click carries the segment that was shown when the button was pressed, even when newer
// output with the same text is shown by then; whether its action is still current is checked elsewhere.
internal sealed class BarSegmentButton : Button
{
    // Sums of widths in whole device pixels are not exact.
    private const double Tolerance = 1e-6;

    private readonly BarContent _content;
    private readonly BarWidget _widget;
    private readonly TextBlock _text = new() { TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly BarSegmentContent _shown;
    private BarSegment? _segment;
    private (bool Pressed, BarSegment? Segment) _press;
    private bool _released;

    public BarSegmentButton(BarContent content, BarWidget widget)
    {
        _content = content;
        _widget = widget;
        _shown = new BarSegmentContent(_text, () => _content.Panel.InvalidateMeasure());
        Content = _shown;
        ClipToBounds = true;
        SetResourceReference(StyleProperty, "Bar.Button");
    }

    public StatusBarNaturalWidths Natural { get; private set; }

    internal BarSegment? Segment => _segment;

    internal TextBlock Text => _text;

    internal BarSegmentContent Shown => _shown;

    public void Apply(BarWidgetView view, BarSegment? segment)
    {
        // Always, also when everything visible is the same: a new run can have other actions behind the same text.
        _segment = segment;
        string text = segment?.Text ?? view.Placeholder;
        BarStyle style = _content.Look!;
        double size = segment?.FontSize ?? style.FontSize;
        FontFamily family = _content.Font(segment?.FontFamily);
        FontStyle slant = segment is null ? FontStyles.Italic : FontStyles.Normal;
        if (_text.Text != text || _text.FontSize != size || _text.FontFamily != family || _text.FontStyle != slant)
        {
            _text.Text = text;
            _text.FontSize = size;
            _text.FontFamily = family;
            _text.FontStyle = slant;

            // The natural width is read by the panel's own pass (a trimmed text alone would not ask for one).
            _content.Panel.InvalidateMeasure();
        }

        // Only the look of it: whose action it is was replaced above. It asks for a layout itself where it needs one.
        _shown.Apply(segment?.Visual, _content.Font(null));

        if (segment is { IsEnabled: true, Color: { } color })
        {
            if (_text.Foreground is not SolidColorBrush brush || _text.ReadLocalValue(TextBlock.ForegroundProperty) != brush || brush.Color != Color.FromRgb(color.Red, color.Green, color.Blue))
            {
                _text.Foreground = BarContent.Brush(color);
            }

            _shown.Ink = _text.Foreground;
        }
        else
        {
            string resource = segment is { IsEnabled: true } ? "Bar.Foreground" : "Bar.Muted";
            _text.SetResourceReference(TextBlock.ForegroundProperty, resource);
            _shown.SetResourceReference(BarSegmentContent.InkProperty, resource);
        }

        BarToolTip.Set(this, segment?.ToolTip ?? view.ToolTip);
        string visual = segment?.VisualText is { Length: > 0 } description ? $" ({description})" : string.Empty;
        string what = segment switch
        {
            null => view.AutomationName,
            { IsEnabled: false } => $"{segment.Text}{visual}, disabled. {view.AutomationName}",
            _ => $"{segment.Text}{visual}. {view.AutomationName}",
        };
        AutomationProperties.SetName(this, what);
    }

    public void MeasureNatural(double height)
    {
        Measure(new Size(double.PositiveInfinity, height));

        // From the label's own width, not by subtracting the decorations from a sum that was rounded to device pixels: with or without
        // them, a label asks for the same. Layout rounding may have rounded its width down, which would trim a text that fits.
        double without = _shown.MeasuredLabel + Math.Max(0, DesiredSize.Width - _shown.DesiredSize.Width);
        double Width(double decorations) => Math.Min(StatusBarLayoutPolicy.MaxWidgetWidth, Math.Ceiling(without + decorations - Tolerance) + 1);
        Natural = new StatusBarNaturalWidths(Width(0), Width(_shown.MeasuredIcon), Width(_shown.MeasuredIcon + _shown.MeasuredValue));
    }

    public void Release()
    {
        _released = true;
        _segment = null;
        _press = default;
    }

    // For tests: what the mouse does.
    internal void Press() => _press = (true, _segment);

    internal void Invoke() => OnClick();

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Press();
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnClick()
    {
        (bool pressed, BarSegment? segment) = _press;
        _press = default;
        base.OnClick();
        if (!_released && IsHitTestVisible && _widget.IsHitTestVisible)
        {
            _content.Raise(new BarWidgetInput(_widget.Id, pressed ? segment : _segment, WantsMenu: false));
        }
    }
}

// Tooltips as plain text: no string is ever parsed for access keys or markup.
internal static class BarToolTip
{
    public static void Set(FrameworkElement element, string text)
    {
        if (element.ToolTip is ToolTip { Content: TextBlock block })
        {
            if (block.Text != text)
            {
                block.Text = text;
            }

            return;
        }

        element.ToolTip = new ToolTip { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 } };
    }
}
