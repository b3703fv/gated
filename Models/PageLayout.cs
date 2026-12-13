using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using gated.Controls;
using gated.Services;

namespace gated.Models;

public sealed class PageLayout : NotifyBase
{
    private string name = "Layout";

    public Guid Id { get; } = Guid.NewGuid();
    public ObservableCollection<PagePlotElement> Elements { get; } = new();

    public string Name
    {
        get => name;
        set => SetField(ref name, string.IsNullOrWhiteSpace(value) ? name : value.Trim(), nameof(Name));
    }
}

public enum PageElementKind
{
    FlowPlot,
    PlatformPlot,
    StatisticTable,
    PlatformStatisticTable,
    LineAnnotation,
    TextAnnotation,
    PopulationHierarchy,
    PolylineAnnotation
}

public enum PageEditorTool
{
    Select,
    Line,
    Polyline,
    Text
}

public enum PageLineStrokeStyle
{
    Solid,
    Dash,
    Dot,
    DashDot
}

public enum PageLineEndStyle
{
    None,
    Arrow,
    Circle,
    Diamond
}

public enum PageTextWeight
{
    Light,
    Normal,
    Medium,
    SemiBold,
    Bold,
    Black
}

public class PagePlotElement : NotifyBase
{
    internal static double TitleHeight => Math.Max(38, Math.Ceiling(Configuration.Preferences.LayoutFontSizePixels * 1.3 + 8));
    internal static double TableRowHeight => Math.Max(20, Math.Ceiling(Configuration.Preferences.LayoutFontSizePixels * 1.3 + 2));
    private double x;
    private double y;
    private double size = 260;
    private double width = 260;
    private double height = 260;
    private string title = "Plot";
    private PlotMode plot_mode = PlotMode.Dotplot;
    private bool show_gridlines = true;
    private bool show_outlier_points = true;
    private bool show_tick_labels;
    private bool use_pseudocolor = true;
    private bool draw_large_dots;
    private bool show_gates = true;
    private bool show_gate_annotations = true;
    private bool show_gate_annotation_names;
    private int contour_level_count = 10;
    private int density_smoothing = 6;
    private PlotColorPalette density_palette = PlotColorPalette.Turbo;

    public Guid Id { get; init; } = Guid.NewGuid();
    public virtual PageElementKind ElementKind => PageElementKind.FlowPlot;
    public virtual double MinimumWidth => 120;
    public virtual double MinimumHeight => 80;
    public virtual bool HasFixedHeight => false;
    public Guid? ParentElementId { get; init; }
    public FlowGroup? Group { get; init; }
    public FlowSample? Sample { get; init; }
    public GateDefinition? Gate { get; init; }
    public PopulationResult? Population { get; init; }
    public bool UsesPopulation { get; init; }
    public PopulationRegion PopulationRegion { get; init; } = PopulationRegion.Primary;
    public AxisSettings XAxis { get; init; } = new();
    public AxisSettings YAxis { get; init; } = new();
    public DotColorSettings DotColor { get; init; } = new();

    public double X
    {
        get => x;
        set => SetField(ref x, Math.Round(value, 1), nameof(X));
    }

    public double Y
    {
        get => y;
        set => SetField(ref y, Math.Round(value, 1), nameof(Y));
    }

    public double Size
    {
        get => size;
        set
        {
            double value_clamped = Math.Round(Math.Clamp(value, 120, 640), 1);
            if (!SetField(ref size, value_clamped, nameof(Size)))
                return;
            width = clamp_width(value_clamped);
            height = clamp_height(value_clamped);
            OnPropertyChanged(nameof(Width));
            OnPropertyChanged(nameof(Height));
            OnPropertyChanged(nameof(Bounds));
        }
    }

    public virtual double Width
    {
        get => width;
        set
        {
            if (SetField(ref width, clamp_width(value), nameof(Width)))
                OnPropertyChanged(nameof(Bounds));
        }
    }

    public virtual double Height
    {
        get => height;
        set
        {
            if (SetField(ref height, clamp_height(value), nameof(Height)))
                OnPropertyChanged(nameof(Bounds));
        }
    }

    private double clamp_width(double value) => Math.Round(Math.Clamp(value, MinimumWidth, 1600), 1);

    protected void SetDimensions(Size dimensions)
    {
        if (width == dimensions.Width && height == dimensions.Height)
            return;
        width = dimensions.Width;
        height = dimensions.Height;
        OnPropertyChanged(nameof(Width));
        OnPropertyChanged(nameof(Height));
        OnPropertyChanged(nameof(Bounds));
    }

    private double clamp_height(double value)
    {
        double minimum = MinimumHeight;
        return Math.Round(HasFixedHeight ? minimum : Math.Clamp(value, minimum, 1200), 1);
    }

    public string Title
    {
        get => title;
        set => SetField(ref title, value ?? "", nameof(Title));
    }

    public PlotMode PlotMode
    {
        get => plot_mode;
        set => SetField(ref plot_mode, value, nameof(PlotMode));
    }

    public bool ShowGridlines
    {
        get => show_gridlines;
        set => SetField(ref show_gridlines, value, nameof(ShowGridlines));
    }

    public bool ShowOutlierPoints
    {
        get => show_outlier_points;
        set => SetField(ref show_outlier_points, value, nameof(ShowOutlierPoints));
    }

    public bool ShowTickLabels
    {
        get => show_tick_labels;
        set => SetField(ref show_tick_labels, value, nameof(ShowTickLabels));
    }

    public bool UsePseudocolor
    {
        get => use_pseudocolor;
        set => SetField(ref use_pseudocolor, value, nameof(UsePseudocolor));
    }

    public bool DrawLargeDots
    {
        get => draw_large_dots;
        set => SetField(ref draw_large_dots, value, nameof(DrawLargeDots));
    }

    public bool ShowGates
    {
        get => show_gates;
        set => SetField(ref show_gates, value, nameof(ShowGates));
    }

    public bool ShowGateAnnotations
    {
        get => show_gate_annotations;
        set => SetField(ref show_gate_annotations, value, nameof(ShowGateAnnotations));
    }

    public bool ShowGateAnnotationNames
    {
        get => show_gate_annotation_names;
        set => SetField(ref show_gate_annotation_names, value, nameof(ShowGateAnnotationNames));
    }

    public int ContourLevelCount
    {
        get => contour_level_count;
        set => SetField(ref contour_level_count, Math.Clamp(value, 2, 80), nameof(ContourLevelCount));
    }

    public int DensitySmoothing
    {
        get => density_smoothing;
        set => SetField(ref density_smoothing, Math.Clamp(value, 0, 12), nameof(DensitySmoothing));
    }

    public PlotColorPalette DensityPalette
    {
        get => density_palette;
        set => SetField(ref density_palette, value, nameof(DensityPalette));
    }

    public bool IsHistogram => PlotMode == PlotMode.Histogram || Gate?.IsOneDimensional == true;

    public Rect Bounds => new(X, Y, Width, Height);
}

public sealed class StatisticTableElement : PagePlotElement
{
    public override PageElementKind ElementKind => PageElementKind.StatisticTable;
    public ObservableCollection<StatisticTableColumn> Columns { get; } = new();
    public override bool HasFixedHeight => true;
    public override double MinimumWidth => table_width(new[] { "Sample" }.Concat(Columns.Select(column => column.Title)));
    public override double MinimumHeight => table_height(Math.Max(1, Group?.Samples.Count ?? 0));

    private static double table_width(IEnumerable<string> columns) =>
        Math.Clamp(20 + columns.Sum(column => Math.Clamp((column?.Length ?? 0) * 7.0 + 22, 54, 190)), 160, 1600);

    private static double table_height(int rows) => TitleHeight + 10 + (rows + 1) * TableRowHeight;
}

public sealed class PlatformPlotElement : PagePlotElement
{
    public override PageElementKind ElementKind => PageElementKind.PlatformPlot;
    public override double MinimumWidth => 160;
    public override double MinimumHeight => 120;
    public Platform? Platform { get; init; }
    public string OutputKey { get; init; } = "";

    private PlatformResultTable? measured_heatmap;
    private string? measured_font;
    private double measured_font_size;
    private ClusterHeatmapView.MatrixMetrics? heatmap_metrics;

    public override double Width
    {
        get => base.Width;
        set
        {
            if (!TryResizeHeatmap(value, null))
                base.Width = value;
        }
    }

    public override double Height
    {
        get => base.Height;
        set
        {
            if (!TryResizeHeatmap(null, value))
                base.Height = value;
        }
    }

    internal bool TryResizeHeatmap(double? width, double? height)
    {
        if (Platform is not ClusterPlatform cluster ||
            cluster.ResultTables.FirstOrDefault(table => table.Key == ClusterAggregationService.ResultKey) is not { } result ||
            result.Columns.Length < 2 || result.Rows.Count == 0)
            return false;

        var preferences = Configuration.Preferences;
        if (!ReferenceEquals(measured_heatmap, result) || measured_font != preferences.LayoutFontFamily ||
            measured_font_size != preferences.LayoutFontSizePixels)
        {
            measured_heatmap = result;
            measured_font = preferences.LayoutFontFamily;
            measured_font_size = preferences.LayoutFontSizePixels;
            heatmap_metrics = ClusterHeatmapView.MeasureLayout(result.Columns[1..],
                result.Rows.Select(row => row[0]).ToArray(), new Typeface(measured_font), measured_font_size);
        }

        var metrics = heatmap_metrics!;
        double requested = metrics.CellSizeFor(
            width is { } w && double.IsFinite(w) ? w : double.PositiveInfinity,
            height is { } h && double.IsFinite(h) ? h - TitleHeight : double.PositiveInfinity);
        if (!double.IsFinite(requested))
            return true;
        var preferred = metrics.PreferredSize;
        double maximum = metrics.CellSizeFor(Math.Max(1600, preferred.Width), Math.Max(1200 - TitleHeight, preferred.Height));
        var dimensions = metrics.SizeFor(Math.Min(requested, maximum));
        SetDimensions(new Size(dimensions.Width, dimensions.Height + TitleHeight));
        return true;
    }
}

public sealed class PlatformStatisticTableElement : PagePlotElement
{
    public override PageElementKind ElementKind => PageElementKind.PlatformStatisticTable;
    public override bool HasFixedHeight => true;
    public override double MinimumWidth
    {
        get
        {
            var visible_layouts = ColumnLayouts.Where(layout => layout.IsVisible).ToArray();
            if (visible_layouts.Length > 0)
                return Math.Clamp(20 + visible_layouts.Sum(layout => layout.Width), 160, 1600);

            var table = Platform is null ? null : gated.ViewModels.Platforms.PlatformCatalog.Get(Platform.Kind).CreatePresentation(Platform).Table(OutputKey);
            if (table is null)
                return 160;
            return Math.Clamp(20 + table.Columns.Sum(column => Math.Clamp((column?.Length ?? 0) * 7.0 + 22, 54, 190)), 160, 1600);
        }
    }
    public override double MinimumHeight
    {
        get
        {
            var table = Platform is null ? null : gated.ViewModels.Platforms.PlatformCatalog.Get(Platform.Kind).CreatePresentation(Platform).Table(OutputKey);
            int rows = table?.Rows.Count ?? Math.Max(1, Platform?.PlatformStatistics.Count ?? 0);
            return TitleHeight + 10 + (rows + 1) * TableRowHeight;
        }
    }
    public Platform? Platform { get; init; }
    public string OutputKey { get; init; } = "";
    public ObservableCollection<PlatformTableColumnLayout> ColumnLayouts { get; } = new();

    public IReadOnlyList<PlatformTableColumnLayout> EnsureColumnLayouts(
        IReadOnlyList<string> columns,
        IReadOnlyList<double>? default_widths = null)
    {
        for (int source_index = 0; source_index < columns.Count; source_index++)
        {
            var layout = ColumnLayouts.FirstOrDefault(item => item.SourceIndex == source_index);
            if (layout is null)
            {
                double width = default_widths is not null && source_index < default_widths.Count
                    ? default_widths[source_index]
                    : 90;
                ColumnLayouts.Add(new PlatformTableColumnLayout
                {
                    SourceIndex = source_index,
                    Name = columns[source_index] ?? "",
                    Width = width
                });
            }
            else if (!string.Equals(layout.Name, columns[source_index], StringComparison.Ordinal))
            {
                layout.Name = columns[source_index] ?? "";
            }
        }

        foreach (var stale in ColumnLayouts.Where(item => item.SourceIndex < 0 || item.SourceIndex >= columns.Count).ToArray())
            ColumnLayouts.Remove(stale);

        return ColumnLayouts.OrderBy(item => item.SourceIndex).ToArray();
    }

    public void SetColumnWidth(int source_index, double width)
    {
        var layout = ColumnLayouts.FirstOrDefault(item => item.SourceIndex == source_index);
        if (layout is null || Math.Abs(layout.Width - width) < 0.05)
            return;
        layout.Width = width;
        Width = MinimumWidth;
        OnPropertyChanged(nameof(ColumnLayouts));
    }

    public bool SetColumnVisibility(int source_index, bool is_visible)
    {
        var layout = ColumnLayouts.FirstOrDefault(item => item.SourceIndex == source_index);
        if (layout is null || layout.IsVisible == is_visible)
            return false;
        if (!is_visible && ColumnLayouts.Count(item => item.IsVisible) <= 1)
            return false;
        layout.IsVisible = is_visible;
        Width = MinimumWidth;
        OnPropertyChanged(nameof(ColumnLayouts));
        return true;
    }
}

public sealed class PopulationHierarchyElement : PagePlotElement
{
    private Guid? selected_sample_id;

    public override PageElementKind ElementKind => PageElementKind.PopulationHierarchy;
    public override bool HasFixedHeight => true;
    public override double MinimumWidth => 360;
    public override double MinimumHeight => TitleHeight + 10 + (1 + population_row_count(Group?.Gates ?? [])) * TableRowHeight;

    private static int population_row_count(IEnumerable<GateDefinition> gates)
    {
        int count = 1;
        foreach (var gate in gates)
        {
            count += gate.PopulationRegions.Count;
            count += population_row_count(gate.Children) - 1;
        }
        return count;
    }

    public Guid? SelectedSampleId
    {
        get => selected_sample_id;
        set => SetField(ref selected_sample_id, value, nameof(SelectedSampleId));
    }
}

public abstract class PageAnnotationElement : PagePlotElement
{
    private Color color = Colors.Black;

    public Color Color
    {
        get => color;
        set
        {
            if (!SetField(ref color, value, nameof(Color)))
                return;
            OnPropertyChanged(nameof(ColorBrush));
        }
    }

    public IBrush ColorBrush => new SolidColorBrush(Color);
}

public class PageLineElement : PageAnnotationElement
{
    private double stroke_width = 2;
    private PageLineStrokeStyle stroke_style;
    private PageLineEndStyle start_end_style;
    private PageLineEndStyle end_end_style = PageLineEndStyle.Arrow;
    private bool start_at_minimum_x = true;
    private bool start_at_minimum_y = true;

    public override PageElementKind ElementKind => PageElementKind.LineAnnotation;
    public override double MinimumWidth => 8;
    public override double MinimumHeight => 8;

    public double StrokeWidth
    {
        get => stroke_width;
        set => SetField(ref stroke_width, Math.Round(Math.Clamp(value, 0.5, 32), 1), nameof(StrokeWidth));
    }

    public PageLineStrokeStyle StrokeStyle
    {
        get => stroke_style;
        set => SetField(ref stroke_style, value, nameof(StrokeStyle));
    }

    public PageLineEndStyle StartEndStyle
    {
        get => start_end_style;
        set => SetField(ref start_end_style, value, nameof(StartEndStyle));
    }

    public PageLineEndStyle EndEndStyle
    {
        get => end_end_style;
        set => SetField(ref end_end_style, value, nameof(EndEndStyle));
    }

    public bool StartAtMinimumX
    {
        get => start_at_minimum_x;
        set => SetField(ref start_at_minimum_x, value, nameof(StartAtMinimumX));
    }

    public bool StartAtMinimumY
    {
        get => start_at_minimum_y;
        set => SetField(ref start_at_minimum_y, value, nameof(StartAtMinimumY));
    }
}

public sealed class PagePolylineElement : PageLineElement
{
    private bool updating_bounds;

    public PagePolylineElement()
    {
        Vertices.CollectionChanged += vertices_changed;
    }

    public override PageElementKind ElementKind => PageElementKind.PolylineAnnotation;
    public ObservableCollection<Point> Vertices { get; } = new();

    public void SetVertices(IEnumerable<Point> points)
    {
        updating_bounds = true;
        Vertices.Clear();
        foreach (var point in points)
            Vertices.Add(point);
        updating_bounds = false;
        update_bounds();
    }

    public void MoveVertex(int index, Point point)
    {
        if (index < 0 || index >= Vertices.Count)
            return;
        Vertices[index] = point;
    }

    public void Translate(Vector offset)
    {
        if (offset == default || Vertices.Count == 0)
            return;
        updating_bounds = true;
        for (int index = 0; index < Vertices.Count; index++)
            Vertices[index] += offset;
        updating_bounds = false;
        update_bounds();
    }

    private void vertices_changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!updating_bounds)
            update_bounds();
        OnPropertyChanged(nameof(Vertices));
    }

    private void update_bounds()
    {
        if (Vertices.Count == 0)
            return;
        X = Math.Max(0, Vertices.Min(point => point.X));
        Y = Math.Max(0, Vertices.Min(point => point.Y));
        Width = Math.Max(MinimumWidth, Vertices.Max(point => point.X) - X);
        Height = Math.Max(MinimumHeight, Vertices.Max(point => point.Y) - Y);
        OnPropertyChanged(nameof(Bounds));
    }
}

public sealed class PageTextElement : PageAnnotationElement
{
    private string text = "Text";
    private double font_size = 13;
    private string font_family = "Roboto";
    private PageTextWeight font_weight = PageTextWeight.Normal;
    private double line_height_ratio = 1.5;

    public override PageElementKind ElementKind => PageElementKind.TextAnnotation;
    public override double MinimumWidth => 40;
    public override double MinimumHeight => 20;

    public string Text
    {
        get => text;
        set => SetField(ref text, value ?? "", nameof(Text));
    }

    public double FontSize
    {
        get => font_size;
        set => SetField(ref font_size, Math.Round(Math.Clamp(value, 6, 144), 1), nameof(FontSize));
    }

    public string FontFamily
    {
        get => font_family;
        set => SetField(ref font_family, string.IsNullOrWhiteSpace(value) ? "Roboto" : value.Trim(), nameof(FontFamily));
    }

    public PageTextWeight FontWeight
    {
        get => font_weight;
        set => SetField(ref font_weight, value, nameof(FontWeight));
    }

    public double LineHeightRatio
    {
        get => line_height_ratio;
        set => SetField(ref line_height_ratio, Math.Round(Math.Clamp(value, 0.5, 4), 2), nameof(LineHeightRatio));
    }
}

public sealed class PlatformTableColumnLayout
{
    private double width = 90;

    public int SourceIndex { get; init; }
    public string Name { get; set; } = "";
    public double Width
    {
        get => width;
        set => width = Math.Round(Math.Clamp(double.IsFinite(value) ? value : 90, 36, 600), 1);
    }
    public bool IsVisible { get; set; } = true;
}

public sealed class StatisticTableColumn
{
    public FlowGroup? Group { get; init; }
    public GateDefinition? Gate { get; init; }
    public StatisticDefinition? Statistic { get; init; }
    public string Title { get; init; } = "";
}
