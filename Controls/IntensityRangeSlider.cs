using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using gated.Models;
using gated.Shared;

namespace gated.Controls;

public sealed class IntensityRangeSlider : Control
{
    public static readonly StyledProperty<PlatformPlotDocument?> DocumentProperty =
        AvaloniaProperty.Register<IntensityRangeSlider, PlatformPlotDocument?>(nameof(Document));

    private bool? dragging_minimum;
    private double? starting_maximum;
    private double track_y => TextElement.GetFontSize(this) + 14;

    static IntensityRangeSlider()
    {
        AffectsRender<IntensityRangeSlider>(DocumentProperty, TextElement.FontFamilyProperty, TextElement.FontSizeProperty);
        AffectsMeasure<IntensityRangeSlider>(TextElement.FontSizeProperty);
    }

    public IntensityRangeSlider() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public PlatformPlotDocument? Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    public event Action<double, double>? RangeChanged;
    public event Action<double>? MaximumCommitted;

    protected override Size MeasureOverride(Size availableSize) => new(180, track_y + 13);

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var track = track_rect();
        var track_brush = new SolidColorBrush(ThemeResources.AppColor(this, "Background4", Colors.Gray));
        context.FillRectangle(track_brush, track, 6);
        if (Document is not { } document ||
            !IntensityAxis.TryCreate(document.XScale, document.Minimum, document.Maximum, out var axis))
            return;

        var (minimum, maximum) = document.DisplayRange ?? (document.Minimum, document.Maximum);
        double left = track_x(axis.Fraction(minimum));
        double right = track_x(axis.Fraction(maximum));
        var text_brush = new SolidColorBrush(ThemeResources.AppColor(this, "Text2", Colors.Gray));
        var major_pen = new Pen(text_brush);
        var minor_pen = new Pen(new SolidColorBrush(ThemeResources.AppColor(this, "Text5", Colors.Gray)));
        foreach (double tick in axis.Ticks(major: false))
        {
            double x = track_x(axis.Fraction(tick));
            context.DrawLine(minor_pen, new Point(x, track_y - 4), new Point(x, track_y - 1));
        }
        double label_end = -4;
        foreach (double tick in axis.Ticks(major: true))
        {
            double x = track_x(axis.Fraction(tick));
            context.DrawLine(major_pen, new Point(x, track_y - 8), new Point(x, track_y - 1));
            var label = IntensityAxis.Text(Configuration.FormatAxisValue(tick), new Typeface(TextElement.GetFontFamily(this)),
                TextElement.GetFontSize(this), text_brush);
            double start = Math.Clamp(x - label.Width / 2, 0, Math.Max(0, Bounds.Width - label.Width));
            if (start < label_end + 4)
                continue;
            context.DrawText(label, new Point(start, 0));
            label_end = start + label.Width;
        }

        var selection_brush = new SolidColorBrush(ThemeResources.AppColor(this, "Border2", Colors.SlateGray));
        context.FillRectangle(selection_brush, new Rect(left, track.Top, Math.Max(0, right - left), track.Height), 6);
        context.DrawEllipse(track_brush, major_pen, new Point(left, track.Center.Y), 5, 5);
        context.DrawEllipse(track_brush, major_pen, new Point(right, track.Center.Y), 5, 5);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            Document is not { } document ||
            !IntensityAxis.TryCreate(document.XScale, document.Minimum, document.Maximum, out var axis))
            return;

        e.Handled = true;
        if (e.ClickCount == 2)
        {
            RangeChanged?.Invoke(document.Minimum, document.Maximum);
            return;
        }

        var (minimum, maximum) = document.DisplayRange ?? (document.Minimum, document.Maximum);
        double x = e.GetPosition(this).X;
        dragging_minimum = Math.Abs(x - track_x(axis.Fraction(minimum))) <= Math.Abs(x - track_x(axis.Fraction(maximum)));
        starting_maximum = dragging_minimum == false ? maximum : null;
        e.Pointer.Capture(this);
        double handle_x = track_x(axis.Fraction(dragging_minimum == true ? minimum : maximum));
        if (Math.Abs(x - handle_x) > 5)
            update_range(x);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (dragging_minimum is null)
            return;
        update_range(e.GetPosition(this).X);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (dragging_minimum is null)
            return;
        double? original_maximum = starting_maximum;
        double? maximum = Document is { } document ? document.DisplayRange?.Maximum ?? document.Maximum : null;
        dragging_minimum = null;
        starting_maximum = null;
        e.Pointer.Capture(null);
        if (original_maximum is { } original && maximum is { } committed && committed != original)
            MaximumCommitted?.Invoke(committed);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        dragging_minimum = null;
        starting_maximum = null;
        base.OnPointerCaptureLost(e);
    }

    private void update_range(double x)
    {
        if (dragging_minimum is not { } move_minimum || Document is not { } document ||
            !IntensityAxis.TryCreate(document.XScale, document.Minimum, document.Maximum, out var axis))
            return;

        var track = track_rect();
        double fraction = Math.Clamp((x - track.Left) / track.Width, 0, 1);
        double gap = Math.Min(0.01, 1 / track.Width);
        var (minimum, maximum) = document.DisplayRange ?? (document.Minimum, document.Maximum);
        if (move_minimum)
            minimum = axis.ValueAt(Math.Min(fraction, Math.Max(0, axis.Fraction(maximum) - gap)));
        else
        {
            maximum = axis.ValueAt(Math.Max(fraction, Math.Min(1, axis.Fraction(minimum) + gap)));
            if (document.XScale.Kind == CoordinateScaleKind.Logicle && maximum <= 0)
                return;
        }
        if (double.IsFinite(minimum) && double.IsFinite(maximum) && minimum < maximum)
            RangeChanged?.Invoke(minimum, maximum);
    }

    private Rect track_rect() => new(8, track_y, Math.Max(1, Bounds.Width - 16), 12);
    private double track_x(double fraction) => track_rect().Left + fraction * track_rect().Width;
}

internal sealed class IntensityAxis
{
    private readonly AxisScale scale;
    private readonly LogicleTransform? logicle;
    private readonly double start;
    private readonly double span;
    private readonly double minimum;
    private readonly double maximum;

    private IntensityAxis(AxisScale scale, double minimum, double maximum)
    {
        this.scale = scale;
        this.minimum = minimum;
        this.maximum = maximum;
        if (scale.Kind == CoordinateScaleKind.Logicle)
            logicle = new LogicleTransform(scale.Logicle);
        start = transform(minimum);
        span = transform(maximum) - start;
    }

    public static bool TryCreate(AxisScale scale, double minimum, double maximum, out IntensityAxis axis)
    {
        axis = new IntensityAxis(scale, minimum, maximum);
        return double.IsFinite(axis.start) && double.IsFinite(axis.span) && axis.span > 0;
    }

    private double transform(double value) => logicle?.Transform(value) ?? scale.Transform(value);
    public double Fraction(double value) => (transform(value) - start) / span;

    public double ValueAt(double fraction)
    {
        if (fraction <= 0) return minimum;
        if (fraction >= 1) return maximum;
        double position = start + fraction * span;
        return logicle?.InverseTransform(position) ?? scale.InverseTransform(position);
    }

    public IEnumerable<double> Ticks(bool major)
    {
        var settings = new AxisSettings
        {
            Minimum = minimum,
            Maximum = maximum,
            ScaleKind = scale.Kind,
            ArcsinhCofactor = scale.ArcsinhCofactor
        };
        settings.Scale.Logicle = scale.Logicle;
        var ticks = major ? Configuration.MajorAxisTicks(settings) : Configuration.MinorAxisTicks(settings);
        var visible = ticks.Where(value => value >= minimum && value <= maximum && double.IsFinite(Fraction(value)))
            .OrderBy(value => value).ToArray();
        if (major && visible.Length < 2)
            return Enumerable.Range(0, 5).Select(index => ValueAt(index / 4.0));
        return visible;
    }

    internal static FormattedText Text(string text, Typeface typeface, double size, IBrush brush) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, brush);
}
