using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using gated.Models;
using gated.Shared;

namespace gated.Controls;

public sealed class IntensityRidgelineView : Control
{
    public static readonly StyledProperty<PlatformPlotDocument?> DocumentProperty =
        AvaloniaProperty.Register<IntensityRidgelineView, PlatformPlotDocument?>(nameof(Document));

    static IntensityRidgelineView()
    {
        AffectsRender<IntensityRidgelineView>(DocumentProperty, TextElement.FontFamilyProperty, TextElement.FontSizeProperty);
        AffectsMeasure<IntensityRidgelineView>(DocumentProperty, TextElement.FontSizeProperty);
    }

    public IntensityRidgelineView() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public PlatformPlotDocument? Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    internal static double PreferredHeight(int lane_count, double font_size) =>
        Math.Max(230, 2.6 * font_size + 24 + (lane_count + 1) * Math.Max(32, 2 * font_size));

    protected override Size MeasureOverride(Size availableSize) =>
        new(180, PreferredHeight(Document?.Ridges?.Count ?? 0, TextElement.GetFontSize(this)));

    public override void Render(DrawingContext context) =>
        Draw(context, new Rect(Bounds.Size), Document,
            ThemeResources.AppColor(this, "Text1", Colors.Black), new Typeface(TextElement.GetFontFamily(this)),
            TextElement.GetFontSize(this), show_ticks: true, show_grid: true);

    internal static void Draw(
        DrawingContext context, Rect bounds, PlatformPlotDocument? document, Color foreground,
        Typeface typeface, double font_size, bool show_ticks, bool show_grid, Rect? layout_frame = null)
    {
        bool is_layout = layout_frame.HasValue;
        double label_space = font_size * 1.3;
        var frame = layout_frame ?? new Rect(bounds.Left + 8, bounds.Top + 4, Math.Max(1, bounds.Width - 16),
            Math.Max(1, bounds.Height - 12 - (show_ticks ? 2 * label_space : label_space)));
        var text = new SolidColorBrush(foreground);
        var frame_pen = is_layout
            ? new Pen(Brushes.Black, 1)
            : new Pen(new SolidColorBrush(Color.FromArgb(112, foreground.R, foreground.G, foreground.B)));
        var grid_pen = is_layout
            ? new Pen(new SolidColorBrush(ThemeResources.AppColor("PlotText3")), 0.8)
            : new Pen(new SolidColorBrush(Color.FromArgb(42, foreground.R, foreground.G, foreground.B)));

        var (minimum, maximum) = document?.DisplayRange ?? (document?.Minimum ?? 0, document?.Maximum ?? 1);
        if (document?.Ridges is not { Count: > 0 } lanes ||
            !IntensityAxis.TryCreate(document.XScale, minimum, maximum, out var axis))
        {
            draw_spines(context, frame, frame_pen, is_layout);
            var empty = IntensityAxis.Text("No visible intensity distributions", typeface, font_size, text);
            context.DrawText(empty, new Point(frame.Center.X - empty.Width / 2, frame.Center.Y - empty.Height / 2));
            return;
        }

        double x_position(double value) => frame.Left + frame.Width * axis.Fraction(value);
        double lane_height = frame.Height / (lanes.Count + 1);
        var ticks = axis.Ticks(major: true).ToArray();
        using (context.PushClip(frame))
        {
            if (show_grid)
                foreach (double value in ticks)
                {
                    double x = x_position(value);
                    context.DrawLine(grid_pen, new Point(x, frame.Top), new Point(x, frame.Bottom));
                }

            for (int index = 0; index < lanes.Count; index++)
            {
                double baseline = frame.Top + (index + 2) * lane_height;
                var lane = lanes[index];
                var series = lane.Series;
                var color = PlatformPalette.ColorForIndex(series.SourceId);
                var stroke = new Pen(new SolidColorBrush(color), 1.6);
                if (show_grid && index + 1 < lanes.Count)
                    context.DrawLine(grid_pen, new Point(frame.Left, baseline), new Point(frame.Right, baseline));
                double peak = series.Y.Where(double.IsFinite).DefaultIfEmpty(0).Max();
                if (peak <= 0)
                    continue;
                var points = visible_curve(series, frame, axis, baseline, lane_height * 1.65 / peak);
                if (points.Count < 2)
                    continue;

                var area = new StreamGeometry();
                var curve = new StreamGeometry();
                using (var fill = area.Open())
                using (var line = curve.Open())
                {
                    fill.BeginFigure(new Point(points[0].X, baseline), true);
                    line.BeginFigure(points[0], false);
                    foreach (var point in points)
                        fill.LineTo(point);
                    foreach (var point in points.Skip(1))
                        line.LineTo(point);
                    fill.LineTo(new Point(points[^1].X, baseline));
                    fill.EndFigure(true);
                    line.EndFigure(false);
                }
                context.DrawGeometry(new SolidColorBrush(Color.FromArgb(118, color.R, color.G, color.B)), null, area);
                context.DrawGeometry(null, stroke, curve);
            }

            for (int index = 0; index < lanes.Count; index++)
            {
                var lane = lanes[index];
                double margin = is_layout ? 12 : 5;
                double top_margin = Math.Min(is_layout ? 9 : 3, lane_height * 0.24);
                double y = frame.Top + (index == 0 ? 0 : (index + 1) * lane_height) + top_margin;
                double lane_font_size = Math.Min(font_size, lane_height * 0.65);
                FormattedText? mean_text = null;
                if (is_layout)
                {
                    string mean = double.IsFinite(lane.MeanIntensity)
                        ? lane.MeanIntensity.ToString("G5", CultureInfo.CurrentCulture)
                        : "—";
                    mean_text = IntensityAxis.Text($"MFI {mean}", typeface, lane_font_size, text);
                }
                double label_x = frame.Left + margin + 9;
                double mean_x = frame.Right - margin - (mean_text?.Width ?? 0);
                double label_width = Math.Max(1, mean_x - label_x - (is_layout ? 10 : 0));
                using var label = new TextLayout(lane.Label, typeface, lane_font_size, text,
                    textTrimming: TextTrimming.CharacterEllipsis, maxWidth: label_width, maxLines: 1);
                var color = PlatformPalette.ColorForIndex(lane.Series.SourceId);
                double marker_size = Math.Min(5, lane_font_size * 0.5);
                context.FillRectangle(new SolidColorBrush(color), new Rect(frame.Left + margin,
                    y + (label.Height - marker_size) / 2, marker_size, marker_size), 1);
                label.Draw(context, new Point(label_x, y));
                if (mean_text is not null)
                    context.DrawText(mean_text, new Point(mean_x, y));
            }
        }

        draw_spines(context, frame, frame_pen, is_layout);
        if (show_ticks || is_layout)
        {
            foreach (double value in axis.Ticks(major: false))
            {
                double x = x_position(value);
                context.DrawLine(frame_pen, new Point(x, frame.Bottom), new Point(x, frame.Bottom + 3));
                if (is_layout)
                    context.DrawLine(frame_pen, new Point(x, frame.Top), new Point(x, frame.Top - 3));
            }
            double last_label_end = bounds.Left - 4;
            foreach (double value in ticks)
            {
                double x = x_position(value);
                context.DrawLine(frame_pen, new Point(x, frame.Bottom), new Point(x, frame.Bottom + 5));
                if (is_layout)
                    context.DrawLine(frame_pen, new Point(x, frame.Top), new Point(x, frame.Top - 5));
                if (!show_ticks)
                    continue;
                var label = IntensityAxis.Text(Configuration.FormatAxisValue(value), typeface, font_size, text);
                double left = Math.Clamp(x - label.Width / 2, bounds.Left, Math.Max(bounds.Left, bounds.Right - label.Width));
                if (left < last_label_end + 4)
                    continue;
                context.DrawText(label, new Point(left, frame.Bottom + 6));
                last_label_end = left + label.Width;
            }
        }
        if (!is_layout)
        {
            var title = IntensityAxis.Text(document.XLabel, typeface, font_size, text);
            context.DrawText(title, new Point(frame.Center.X - title.Width / 2, bounds.Bottom - label_space));
        }
    }

    private static void draw_spines(DrawingContext context, Rect frame, Pen pen, bool is_layout)
    {
        if (is_layout)
            context.DrawRectangle(null, pen, frame);
        else
            context.DrawLine(pen, frame.BottomLeft, frame.BottomRight);
    }

    private static List<Point> visible_curve(PlatformPlotSeries series, Rect frame, IntensityAxis axis,
        double baseline, double amplitude)
    {
        int count = Math.Min(series.X.Length, series.Y.Length);
        var points = new List<Point>(count);
        Point? previous = null;
        for (int index = 0; index < count; index++)
        {
            if (!double.IsFinite(series.X[index]) || !double.IsFinite(series.Y[index]))
                continue;
            double x = frame.Left + frame.Width * axis.Fraction(series.X[index]);
            if (!double.IsFinite(x))
                continue;
            var point = new Point(x, baseline - Math.Max(0, series.Y[index]) * amplitude);
            if (previous is { } prior && x > prior.X)
            {
                if (prior.X < frame.Left && x > frame.Left)
                    points.Add(interpolate(prior, point, frame.Left));
                if (prior.X < frame.Right && x > frame.Right)
                {
                    points.Add(interpolate(prior, point, frame.Right));
                    break;
                }
            }
            if (x >= frame.Left && x <= frame.Right)
                points.Add(point);
            previous = point;
        }
        return points;
    }

    private static Point interpolate(Point start, Point end, double x) =>
        new(x, start.Y + (end.Y - start.Y) * ((x - start.X) / (end.X - start.X)));
}
