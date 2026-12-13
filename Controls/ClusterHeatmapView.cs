using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using gated.Models;
using gated.Shared;

namespace gated.Controls;

public sealed class ClusterHeatmapView : Control
{
    public static readonly StyledProperty<PlatformPlotDocument?> DocumentProperty =
        AvaloniaProperty.Register<ClusterHeatmapView, PlatformPlotDocument?>(nameof(Document));

    static ClusterHeatmapView()
    {
        AffectsRender<ClusterHeatmapView>(DocumentProperty, TextElement.FontFamilyProperty, TextElement.FontSizeProperty);
        AffectsMeasure<ClusterHeatmapView>(DocumentProperty, TextElement.FontFamilyProperty, TextElement.FontSizeProperty);
    }

    public ClusterHeatmapView() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public PlatformPlotDocument? Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    private const double label_margin = 8;
    private const double cell_gap = 3;
    private const double padding = 4;
    private const double label_angle = Math.PI / 3;

    internal static Size PreferredSize(ClusterHeatmap data, Typeface typeface, double font_size) =>
        measure_matrix(data.Features, data.Populations, typeface, font_size, Brushes.Black).Metrics.PreferredSize;

    protected override Size MeasureOverride(Size availableSize) =>
        Document?.Heatmap is { } data
            ? PreferredSize(data, new Typeface(TextElement.GetFontFamily(this)), TextElement.GetFontSize(this))
            : default;

    public override void Render(DrawingContext context) =>
        Draw(context, new Rect(Bounds.Size), Document?.Heatmap, new Typeface(TextElement.GetFontFamily(this)),
            TextElement.GetFontSize(this), ThemeResources.AppColor(this, "Text1", Colors.Black));

    internal static void Draw(DrawingContext context, Rect bounds, ClusterHeatmap? data,
        Typeface typeface, double fontSize, Color foreground)
    {
        var brush = new SolidColorBrush(foreground);
        if (data is null)
        {
            var empty = IntensityAxis.Text("No cluster heatmap data", typeface, fontSize, brush);
            context.DrawText(empty, new Point(bounds.Center.X - empty.Width / 2, bounds.Center.Y - empty.Height / 2));
            return;
        }

        var layout = measure_matrix(data.Features, data.Populations, typeface, fontSize, brush);
        var metrics = layout.Metrics;
        double cell_size = metrics.CellSizeFor(bounds.Width, bounds.Height);
        using var transform = context.PushTransform(Matrix.CreateTranslation(bounds.X, bounds.Y));
        var palette = PlotColorMaps.Get(data.Palette);
        var finite = data.Values.Cast<double>().Where(double.IsFinite).ToArray();
        double min = data.Normalized || finite.Length == 0 ? 0 : finite.Min();
        double max = data.Normalized || finite.Length == 0 ? 1 : finite.Max();
        double pitch = cell_size + cell_gap;
        var missing = new SolidColorBrush(Color.FromArgb(90, 128, 128, 128));
        for (int column = 0; column < data.Features.Length; column++)
        {
            var label = layout.Columns[column];
            var anchor = new Point(metrics.Left + column * pitch + cell_size / 2,
                metrics.Top - label_margin - Math.Cos(label_angle) * label.Height / 2);
            using (context.PushTransform(Matrix.CreateRotation(-label_angle) * Matrix.CreateTranslation(anchor.X, anchor.Y)))
                context.DrawText(label, new Point(0, -label.Height / 2));
        }
        for (int row = 0; row < data.Populations.Length; row++)
        {
            double y = metrics.Top + row * pitch;
            var label = layout.Rows[row];
            context.DrawText(label, new Point(metrics.Left - label_margin - label.Width,
                y + (cell_size - label.Height) / 2));
            for (int column = 0; column < data.Features.Length; column++)
            {
                double value = data.Values[row, column];
                var fill = double.IsFinite(value)
                    ? new SolidColorBrush(palette.ColorAt(max > min ? (value - min) / (max - min) : 0.5)) : missing;
                context.FillRectangle(fill, new Rect(metrics.Left + column * pitch, y, cell_size, cell_size));
            }
        }
    }

    internal static MatrixMetrics MeasureLayout(string[] columns, string[] rows, Typeface typeface, double font_size) =>
        measure_matrix(columns, rows, typeface, font_size, Brushes.Black).Metrics;

    private static MatrixLayout measure_matrix(string[] feature_labels, string[] population_labels,
        Typeface typeface, double font_size, IBrush brush)
    {
        var columns = feature_labels.Select(label => IntensityAxis.Text(label, typeface, font_size, brush)).ToArray();
        var rows = population_labels.Select(label => IntensityAxis.Text(label, typeface, font_size, brush)).ToArray();
        double sin = Math.Sin(label_angle);
        double cos = Math.Cos(label_angle);
        double minimum_cell = Math.Max(rows.Max(label => label.Height), columns.Max(label => label.Height) / sin - cell_gap);
        double left = padding + Math.Max(rows.Max(label => label.Width) + label_margin,
            columns[0].Height * sin / 2 - minimum_cell / 2);
        double top = padding + columns.Max(label => label.Width * sin + label.Height * cos) + label_margin;
        var right_extents = columns.Select(label => label.Width * cos + label.Height * sin / 2).ToArray();
        return new MatrixLayout(columns, rows, new MatrixMetrics(left, top, minimum_cell, right_extents, rows.Length));
    }

    private sealed record MatrixLayout(FormattedText[] Columns, FormattedText[] Rows, MatrixMetrics Metrics);

    internal sealed record MatrixMetrics(double Left, double Top, double MinimumCellSize, double[] RightExtents, int RowCount)
    {
        private double base_width => Left + padding + (RightExtents.Length - 1) * cell_gap;
        private double base_height => Top + padding + (RowCount - 1) * cell_gap;

        public Size PreferredSize => SizeFor(Math.Max(24, Math.Ceiling(MinimumCellSize + padding)));

        public Size SizeFor(double cell)
        {
            double width = base_width + RightExtents.Length * cell;
            for (int column = 0; column < RightExtents.Length; column++)
                width = Math.Max(width, label_offset(column) + (column + 0.5) * cell);
            return new Size(width, base_height + RowCount * cell);
        }

        public double CellSizeFor(double width, double height)
        {
            double cell = Math.Min((width - base_width) / RightExtents.Length, (height - base_height) / RowCount);
            for (int column = 0; column < RightExtents.Length; column++)
                cell = Math.Min(cell, (width - label_offset(column)) / (column + 0.5));
            return Math.Max(MinimumCellSize, cell);
        }

        private double label_offset(int column) => Left + padding + column * cell_gap + RightExtents[column];
    }
}
