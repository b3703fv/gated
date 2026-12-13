using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Threading;
using gated.Models;
using gated.ViewModels;
using gated.ViewModels.Platforms;

namespace gated.Controls;

public sealed class PageElementContextRequestedEventArgs(PagePlotElement element, Point point) : EventArgs
{
    public PagePlotElement Element { get; } = element;
    public Point Point { get; } = point;
}

public sealed class PageEditorView : Control
{
    public const string ProjectNodeDataFormat = "gated/project-node";
    public const string ProjectNodePayloadPrefix = "gated/node:";
    public static ProjectNode? DraggedProjectNode { get; set; }
    public static Func<string, ProjectNode?>? ResolveProjectNodeByKey { get; set; }

    public static readonly StyledProperty<IEnumerable?> ElementsProperty =
        AvaloniaProperty.Register<PageEditorView, IEnumerable?>(nameof(Elements));

    public static readonly StyledProperty<PagePlotElement?> SelectedElementProperty =
        AvaloniaProperty.Register<PageEditorView, PagePlotElement?>(nameof(SelectedElement));
    public static readonly StyledProperty<IReadOnlyList<PagePlotElement>> MultipleSelectedElementsProperty =
        AvaloniaProperty.Register<PageEditorView, IReadOnlyList<PagePlotElement>>(nameof(MultipleSelectedElements), []);

    public static readonly StyledProperty<ICommand?> AddElementCommandProperty =
        AvaloniaProperty.Register<PageEditorView, ICommand?>(nameof(AddElementCommand));

    public static readonly StyledProperty<PageEditorTool> ActiveToolProperty =
        AvaloniaProperty.Register<PageEditorView, PageEditorTool>(nameof(ActiveTool), PageEditorTool.Select);

    public static readonly StyledProperty<Size> ViewportSizeProperty =
        AvaloniaProperty.Register<PageEditorView, Size>(nameof(ViewportSize));

    public static readonly StyledProperty<int> RefreshRevisionProperty =
        AvaloniaProperty.Register<PageEditorView, int>(nameof(RefreshRevision));

    private static double title_space => PagePlotElement.TitleHeight;
    private static double left_axis_label_space => Math.Max(30, layout_font_size * 1.6);
    private static double left_tick_label_space => Math.Max(28, layout_font_size * 2.7);
    private const double right_spine_space = 14;
    private static double bottom_axis_label_space => Math.Max(30, layout_font_size * 1.5);
    private static double bottom_tick_label_space => Math.Max(18, layout_font_size * 1.3 + 4);
    private const double workspace_margin = 60;
    private const double minimum_workspace_width = 1800;
    private const double minimum_workspace_height = 1200;
    private const int raster_size = 260;
    private const double large_dot_radius = 1.75;
    private const double large_dot_opacity = 0.6;
    private const double scrollbar_margin = 8;
    private const double scrollbar_thickness = 10;
    private const double scrollbar_minimum_thumb = 36;
    private const double a4_width = 793.7;
    private const double a4_height = 1122.5;
    private static double table_row_height => PagePlotElement.TableRowHeight;
    private static double layout_font_size => Configuration.Preferences.LayoutFontSizePixels;
    private const double table_column_resize_tolerance = 4;
    private const double text_annotation_padding = 8;
    private static readonly Cursor table_column_resize_cursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor default_cursor = new(StandardCursorType.Arrow);
    private static readonly Cursor annotation_cursor = new(StandardCursorType.Cross);
    private static readonly Cursor pan_cursor = new(StandardCursorType.SizeAll);
    private IPointer? pan_pointer;
    private Point pan_start_viewport;
    private Vector pan_start_offset;
    private PagePlotElement? captured_element;
    private Point? marquee_start;
    private Rect? marquee;
    private PagePlotElement[] marquee_base_selection = [];
    private SelectionMove[] moving_selection = [];
    private Rect moving_selection_bounds;
    private bool has_moved_selection;
    private sealed record SelectionMove(PagePlotElement Element, Point Origin, Point[]? Vertices);
    private bool drawing_annotation;
    private bool drawing_polyline;
    private Point annotation_start_page;
    private Point annotation_end_page;
    private readonly List<Point> polyline_vertices = [];
    private PagePolylineElement? dragged_polyline;
    private int dragged_polyline_vertex = -1;
    private Point[] dragged_polyline_start_vertices = [];
    private PlatformStatisticTableElement? resized_table_element;
    private int resized_table_source_index = -1;
    private double resized_table_start_width;
    private Point drag_start_page;
    private Point drag_start_viewport;
    private Vector drag_start_scroll_offset;
    private double drag_start_x;
    private double drag_start_y;
    private double drag_start_size;
    private double drag_start_width;
    private double drag_start_height;
    private bool resizing;
    private ScrollDragKind scroll_drag_kind = ScrollDragKind.None;
    private ResizeCorner resize_corner = ResizeCorner.None;
    private Vector scroll_offset;
    private double render_scale = 1;
    private bool use_visual_root_render_scale = true;
    private bool apply_rasterization_resolution;
    private INotifyCollectionChanged? subscribed_elements;
    private PagePlotElement[] subscribed_page_elements = [];
    private Size content_extent;
    private double? active_vertical_snap_guide;
    private double? active_horizontal_snap_guide;
    private readonly Dictionary<Guid, (string Key, DensityGrid? Grid)> density_grid_cache = new();
    private readonly Dictionary<Guid, (string Key, ContourGeometry? Geometry)> contour_geometry_cache = new();
    private readonly Dictionary<Guid, (string Key, WriteableBitmap? Bitmap)> plot_bitmap_cache = new();
    private readonly Dictionary<Guid, (string Key, RenderTargetBitmap Bitmap)> element_bitmap_cache = new();
    private readonly HashSet<Guid> refreshing_element_ids = new();
    private readonly HashSet<Platform> subscribed_plot_platforms = [];
    private readonly HashSet<PlatformPopulationInput> subscribed_plot_populations = [];
    private CancellationTokenSource? render_cache_refresh_cancellation;

    public event EventHandler<PageElementContextRequestedEventArgs>? ElementContextRequested;

    static PageEditorView()
    {
        AffectsRender<PageEditorView>(ElementsProperty, SelectedElementProperty, MultipleSelectedElementsProperty, RefreshRevisionProperty);
    }

    public PageEditorView()
    {
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, drag_over);
        DragDrop.AddDropHandler(this, drop_node);
    }

    public IEnumerable? Elements
    {
        get => GetValue(ElementsProperty);
        set => SetValue(ElementsProperty, value);
    }

    public PagePlotElement? SelectedElement
    {
        get => GetValue(SelectedElementProperty);
        set => SetValue(SelectedElementProperty, value);
    }

    public IReadOnlyList<PagePlotElement> MultipleSelectedElements
    {
        get => GetValue(MultipleSelectedElementsProperty);
        set => SetValue(MultipleSelectedElementsProperty, value);
    }

    public ICommand? AddElementCommand
    {
        get => GetValue(AddElementCommandProperty);
        set => SetValue(AddElementCommandProperty, value);
    }

    public PageEditorTool ActiveTool
    {
        get => GetValue(ActiveToolProperty);
        set => SetValue(ActiveToolProperty, value);
    }

    public Size ViewportSize
    {
        get => GetValue(ViewportSizeProperty);
        set => SetValue(ViewportSizeProperty, value);
    }

    public int RefreshRevision
    {
        get => GetValue(RefreshRevisionProperty);
        set => SetValue(RefreshRevisionProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        update_render_scale_from_visual_root();
        var bounds = Bounds;
        context.FillRectangle(Brushes.White, bounds);

        var clip = new Rect(bounds.Size);
        using (context.PushClip(clip))
        using (context.PushTransform(Matrix.CreateTranslation(-scroll_offset.X, -scroll_offset.Y)))
        {
            foreach (var element in render_order(PageElements))
                draw_page_element(context, element);
            if (drawing_annotation || drawing_polyline)
                draw_annotation_preview(context);
            draw_snap_guides(context, new Rect(scroll_offset.X, scroll_offset.Y, bounds.Width, bounds.Height));
            draw_a4_grid(context, workspace_size());
            if (MultipleSelectedElements.Count > 1)
            {
                var color = gated.Shared.ThemeResources.AppColor("PlotTheme4", Colors.DodgerBlue);
                var pen = new Pen(new SolidColorBrush(color), 1, DashStyle.Dash);
                foreach (var element in MultipleSelectedElements)
                    context.DrawRectangle(null, pen, element.Bounds);
            }
            else if (SelectedElement is not null)
            {
                draw_selection_border(context, SelectedElement);
                draw_resize_grips(context, SelectedElement);
            }
            if (marquee is { } area)
            {
                var color = gated.Shared.ThemeResources.AppColor("PlotTheme4", Colors.DodgerBlue);
                context.DrawRectangle(new SolidColorBrush(Color.FromArgb(35, color.R, color.G, color.B)),
                    new Pen(new SolidColorBrush(color), 1), area);
            }
        }
        draw_manual_scrollbars(context, bounds);
    }

    public void RefreshRenderCachesSequentially(IEnumerable? elements)
    {
        var work_items = (elements ?? Array.Empty<PagePlotElement>())
            .OfType<PagePlotElement>()
            .Where(element => element.ElementKind == PageElementKind.FlowPlot)
            .Select(element => new LayoutCacheWorkItem(
                element,
                density_grid_key(element),
                contour_geometry_key(element),
                element.PlotMode == PlotMode.Contour))
            .ToArray();
        if (work_items.Length == 0)
            return;

        render_cache_refresh_cancellation?.Cancel();
        render_cache_refresh_cancellation?.Dispose();
        render_cache_refresh_cancellation = new CancellationTokenSource();
        var token = render_cache_refresh_cancellation.Token;
        refreshing_element_ids.Clear();
        foreach (var item in work_items)
            refreshing_element_ids.Add(item.Element.Id);

        _ = refresh_render_caches_sequentially_async(work_items, token);
    }

    public void RefreshElementRenderCache(PagePlotElement element)
    {
        remove_element_caches(element.Id);
        InvalidateVisual();
    }

    public IReadOnlyList<PlatformTableColumnLayout> EnsurePlatformTableColumnLayouts(PlatformStatisticTableElement element)
    {
        var (columns, rows, _) = platform_statistic_table_data(element.Platform, element.OutputKey);
        var table = table_rect_for(element.Bounds);
        var defaults = table_column_widths(columns, rows, table.Width);
        return element.EnsureColumnLayouts(columns, defaults);
    }

    private async Task refresh_render_caches_sequentially_async(IReadOnlyList<LayoutCacheWorkItem> work_items, CancellationToken token)
    {
        foreach (var item in work_items)
        {
            LayoutCacheResult result;
            try
            {
                result = await Task.Run(() => create_layout_cache_result(item), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (token.IsCancellationRequested)
                return;

            density_grid_cache[result.ElementId] = (result.DensityKey, result.Grid);
            if (result.NeedsContour)
                contour_geometry_cache[result.ElementId] = (result.ContourKey, result.Contour);
            else
                contour_geometry_cache.Remove(result.ElementId);
            plot_bitmap_cache.Remove(result.ElementId);
            element_bitmap_cache.Remove(result.ElementId);
            refreshing_element_ids.Remove(result.ElementId);
            InvalidateVisual();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }

    private LayoutCacheResult create_layout_cache_result(LayoutCacheWorkItem item)
    {
        var grid = create_density_grid(item.Element);
        ContourGeometry? contour = null;
        if (item.NeedsContour && grid is not null)
        {
            var normalized = smooth_density(normalized_density_grid(grid.Density, grid.MaxDensity), item.Element.DensitySmoothing);
            contour = new ContourGeometry(create_contour_segments(normalized, contour_levels(item.Element.ContourLevelCount)), normalized.GetLength(0));
        }

        return new LayoutCacheResult(item.Element.Id, item.DensityKey, grid, item.ContourKey, contour, item.NeedsContour);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ElementsProperty)
            resubscribe_elements();
        if (change.Property == ViewportSizeProperty)
            update_workspace_size();
        if (change.Property == RefreshRevisionProperty)
            clear_render_caches();
        if (change.Property == ActiveToolProperty)
        {
            if (drawing_annotation || drawing_polyline)
            {
                drawing_annotation = false;
                drawing_polyline = false;
                polyline_vertices.Clear();
                InvalidateVisual();
            }
            Cursor = is_annotation_tool(ActiveTool)
                ? annotation_cursor
                : default_cursor;
        }
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        update_render_scale_from_visual_root();
        clear_render_caches();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var viewport_point = e.GetPosition(this);
        if (pan_pointer is not null)
        {
            e.Handled = true;
            return;
        }
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.MiddleButtonPressed)
        {
            drawing_annotation = false;
            clear_pointer_drag();
            pan_pointer = e.Pointer;
            pan_start_viewport = viewport_point;
            pan_start_offset = scroll_offset;
            Cursor = pan_cursor;
            e.Pointer.Capture(this);
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (marquee_start is not null || moving_selection.Length > 0)
        {
            e.Handled = true;
            return;
        }
        if (try_begin_scroll_drag(viewport_point, e))
            return;

        var point = to_page_point(viewport_point);
        bool left_pressed = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
        if (left_pressed)
            Focus();
        bool right_pressed = e.GetCurrentPoint(this).Properties.IsRightButtonPressed;
        bool toggle_selection = (e.KeyModifiers & KeyModifiers.Control) != 0;
        var hit = PageElements.Where(item => item is PageLineElement).Reverse()
            .Concat(PageElements.Where(item => item is not PageLineElement).Reverse())
            .FirstOrDefault(item => hit_test_element(item, point));
        if (ActiveTool == PageEditorTool.Select && left_pressed &&
            (toggle_selection || MultipleSelectedElements.Count > 1 || hit is null))
        {
            if (toggle_selection && hit is not null)
            {
                var selection = current_selection().ToList();
                if (!selection.Remove(hit))
                    selection.Add(hit);
                set_selection(selection);
                e.Handled = true;
                return;
            }
            if (hit is not null && MultipleSelectedElements.Contains(hit))
            {
                begin_group_move(point);
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
            if (hit is null && (SelectedElement is null || toggle_selection ||
                resize_corner_at(SelectedElement, point) == ResizeCorner.None))
            {
                marquee_base_selection = toggle_selection ? current_selection().ToArray() : [];
                if (!toggle_selection)
                    set_selection([]);
                marquee_start = point;
                marquee = null;
                ContextMenu = null;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
        }
        if (right_pressed && hit is not null && MultipleSelectedElements.Contains(hit))
        {
            ElementContextRequested?.Invoke(this, new PageElementContextRequestedEventArgs(hit, viewport_point));
            e.Handled = true;
            return;
        }
        if (ActiveTool == PageEditorTool.Polyline && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            if (!drawing_polyline)
            {
                drawing_polyline = true;
                polyline_vertices.Clear();
                polyline_vertices.Add(point);
                annotation_end_page = point;
                set_selection([]);
            }
            else if (e.ClickCount >= 2)
            {
                add_polyline_vertex(point);
                complete_polyline_annotation();
            }
            else
            {
                add_polyline_vertex(point);
            }
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (ActiveTool is PageEditorTool.Line or PageEditorTool.Text &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            drawing_annotation = true;
            annotation_start_page = point;
            annotation_end_page = point;
            set_selection([]);
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (ActiveTool == PageEditorTool.Select && MultipleSelectedElements.Count <= 1 &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            try_polyline_vertex_at(point, out var vertex_polyline, out int vertex_index))
        {
            SelectedElement = vertex_polyline;
            dragged_polyline = vertex_polyline;
            dragged_polyline_vertex = vertex_index;
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        var element = SelectedElement is not null && resize_corner_at(SelectedElement, point) != ResizeCorner.None
            ? SelectedElement
            : hit;
        set_selection(element is null ? [] : [element]);
        if (element is null)
        {
            ContextMenu = null;
            if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            {
                e.Handled = true;
            }
            InvalidateVisual();
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            ElementContextRequested?.Invoke(this, new PageElementContextRequestedEventArgs(element, viewport_point));
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        if (element is PlatformStatisticTableElement table_element &&
            try_table_column_boundary_at(table_element, point, out int source_index, out double column_width))
        {
            resized_table_element = table_element;
            resized_table_source_index = source_index;
            resized_table_start_width = column_width;
            drag_start_page = point;
            Cursor = table_column_resize_cursor;
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
            return;
        }

        captured_element = element;
        drag_start_page = point;
        drag_start_viewport = viewport_point;
        drag_start_x = element.X;
        drag_start_y = element.Y;
        drag_start_size = element.Size;
        drag_start_width = element.Width;
        drag_start_height = element.Height;
        dragged_polyline_start_vertices = element is PagePolylineElement polyline
            ? polyline.Vertices.ToArray()
            : [];
        resize_corner = resize_corner_at(element, point);
        resizing = resize_corner != ResizeCorner.None;
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (pan_pointer is not null)
        {
            if (ReferenceEquals(pan_pointer, e.Pointer))
                set_scroll_offset(pan_start_offset - (e.GetPosition(this) - pan_start_viewport));
            e.Handled = true;
            return;
        }
        if (scroll_drag_kind != ScrollDragKind.None)
        {
            update_scroll_drag(e.GetPosition(this));
            e.Handled = true;
            return;
        }

        var viewport_point = e.GetPosition(this);
        var point = to_page_point(viewport_point);
        if (marquee_start is not null || moving_selection.Length > 0)
        {
            update_selection_drag(point);
            e.Handled = true;
            return;
        }
        if (drawing_polyline)
        {
            annotation_end_page = point;
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (drawing_annotation)
        {
            annotation_end_page = point;
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (dragged_polyline is not null)
        {
            dragged_polyline.MoveVertex(dragged_polyline_vertex, snap_polyline_vertex(dragged_polyline, dragged_polyline_vertex, point));
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (resized_table_element is not null)
        {
            double requested_width = resized_table_start_width + point.X - drag_start_page.X;
            resized_table_element.SetColumnWidth(resized_table_source_index, requested_width);
            remove_element_caches(resized_table_element.Id);
            Cursor = table_column_resize_cursor;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (captured_element is null)
        {
            Cursor = is_annotation_tool(ActiveTool)
                ? annotation_cursor
                : MultipleSelectedElements.Count <= 1 && table_column_boundary_at(point)
                    ? table_column_resize_cursor : default_cursor;
            return;
        }

        if (captured_element is PagePolylineElement polyline)
        {
            var offset = point - drag_start_page;
            polyline.SetVertices(dragged_polyline_start_vertices.Select(vertex =>
                new Point(Math.Max(0, vertex.X + offset.X), Math.Max(0, vertex.Y + offset.Y))));
        }
        else if (resizing)
        {
            if (captured_element is PlatformPlotElement { Platform: ClusterPlatform } heatmap)
            {
                var delta = point - drag_start_page;
                bool horizontal = moves_left(resize_corner) || moves_right(resize_corner);
                bool vertical = moves_top(resize_corner) || moves_bottom(resize_corner);
                if (horizontal && vertical)
                {
                    horizontal = Math.Abs(delta.X) >= Math.Abs(delta.Y);
                    vertical = !horizontal;
                }
                double width = drag_start_width + (moves_left(resize_corner) ? -delta.X : delta.X);
                double height = drag_start_height + (moves_top(resize_corner) ? -delta.Y : delta.Y);
                if (heatmap.TryResizeHeatmap(horizontal ? width : null, vertical ? height : null))
                    apply_resized_rect(heatmap, new Size(heatmap.Width, heatmap.Height));
            }
            else if (is_free_aspect_element(captured_element))
            {
                var requested = requested_rect_size(captured_element, point);
                var snapped = snap_rect_size(captured_element, requested);
                apply_resized_rect(captured_element, snapped);
                captured_element.Width = snapped.Width;
                captured_element.Height = snapped.Height;
            }
            else
            {
                double requested = requested_square_size(point);
                captured_element.Size = snap_size(captured_element, requested);
                apply_resized_square(captured_element);
            }
        }
        else
        {
            captured_element.X = Math.Max(0, drag_start_x + point.X - drag_start_page.X);
            captured_element.Y = Math.Max(0, drag_start_y + point.Y - drag_start_page.Y);
            snap_position(captured_element);
        }

        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (pan_pointer is not null)
        {
            if (ReferenceEquals(pan_pointer, e.Pointer) &&
                e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.MiddleButtonReleased)
            {
                end_pan();
                e.Pointer.Capture(null);
            }
            e.Handled = true;
            return;
        }
        if (drawing_polyline)
        {
            e.Handled = true;
            return;
        }
        if (marquee_start is not null || moving_selection.Length > 0)
        {
            if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonReleased)
            {
                update_selection_drag(to_page_point(e.GetPosition(this)));
                clear_pointer_drag();
                e.Pointer.Capture(null);
                update_content_extent();
            }
            e.Handled = true;
            return;
        }
        if (drawing_annotation)
        {
            drawing_annotation = false;
            annotation_end_page = to_page_point(e.GetPosition(this));
            var kind = ActiveTool == PageEditorTool.Line
                ? PageElementKind.LineAnnotation
                : PageElementKind.TextAnnotation;
            var request = new PageAnnotationRequest(kind, annotation_start_page, annotation_end_page);
            if (AddElementCommand?.CanExecute(request) == true)
                AddElementCommand.Execute(request);
            e.Pointer.Capture(null);
            e.Handled = true;
            update_content_extent();
            InvalidateVisual();
            return;
        }
        clear_pointer_drag();
        Cursor = default_cursor;
        e.Pointer.Capture(null);
        update_content_extent();
        InvalidateVisual();
    }

    private void clear_pointer_drag()
    {
        marquee_start = null;
        marquee = null;
        marquee_base_selection = [];
        moving_selection = [];
        has_moved_selection = false;
        captured_element = null;
        dragged_polyline = null;
        dragged_polyline_vertex = -1;
        dragged_polyline_start_vertices = [];
        resized_table_element = null;
        resized_table_source_index = -1;
        resizing = false;
        resize_corner = ResizeCorner.None;
        scroll_drag_kind = ScrollDragKind.None;
        active_vertical_snap_guide = null;
        active_horizontal_snap_guide = null;
    }

    private void end_pan()
    {
        pan_pointer = null;
        Cursor = is_annotation_tool(ActiveTool) ? annotation_cursor : default_cursor;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (ReferenceEquals(pan_pointer, e.Pointer))
            end_pan();
        if (marquee_start is not null || moving_selection.Length > 0)
        {
            clear_pointer_drag();
            update_content_extent();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (pan_pointer is null && captured_element is null && resized_table_element is null && scroll_drag_kind == ScrollDragKind.None)
            Cursor = is_annotation_tool(ActiveTool) ? annotation_cursor : default_cursor;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        double delta = -e.Delta.Y * 72;
        var requested = (e.KeyModifiers & KeyModifiers.Shift) != 0
            ? new Vector(scroll_offset.X + delta, scroll_offset.Y)
            : new Vector(scroll_offset.X, scroll_offset.Y + delta);
        set_scroll_offset(requested);
        e.Handled = true;
    }

    public void SaveBitmap(string file_path, bool transparent_background, double dpi, bool apply_rasterization_resolution)
    {
        dpi = double.IsFinite(dpi) ? Math.Clamp(dpi, 72, 1200) : 300;
        double scale = dpi / 96.0;
        var elements = PageElements;
        var renderer = new PageEditorView
        {
            Elements = elements,
            render_scale = scale,
            use_visual_root_render_scale = false,
            apply_rasterization_resolution = apply_rasterization_resolution
        };
        string svg_text = renderer.build_svg(elements, include_background: !transparent_background);
        using var svg = new Svg.Skia.SKSvg();
        if (svg.FromSvg(svg_text) is null)
            throw new InvalidDataException("The layout could not be prepared for bitmap export.");

        bool jpeg = Path.GetExtension(file_path).Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetExtension(file_path).Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
        var format = jpeg ? SkiaSharp.SKEncodedImageFormat.Jpeg : SkiaSharp.SKEncodedImageFormat.Png;
        var background = transparent_background && !jpeg ? SkiaSharp.SKColors.Transparent : SkiaSharp.SKColors.White;
        if (!svg.Save(file_path, background, format, jpeg ? 92 : 100, (float)scale, (float)scale))
            throw new IOException("The layout bitmap could not be written.");
    }

    public void SaveSvg(string file_path)
    {
        System.IO.File.WriteAllText(file_path, build_svg(PageElements, include_background: true));
    }

    private string build_svg(IReadOnlyList<PagePlotElement> elements, bool include_background)
    {
        var svg = new StringBuilder();
        var export_size = export_size_for(elements);
        svg.AppendLine($"""<svg xmlns="http://www.w3.org/2000/svg" width="{svg_number(export_size.Width)}" height="{svg_number(export_size.Height)}" viewBox="0 0 {svg_number(export_size.Width)} {svg_number(export_size.Height)}" font-family="{escape_xml(Configuration.Preferences.LayoutFontFamily)}" font-size="{svg_number(layout_font_size)}">""");
        if (include_background)
            svg.AppendLine("""<rect width="100%" height="100%" fill="white"/>""");
        foreach (var element in render_order(elements))
        {
            svg.AppendLine($"""<g transform="translate({element.X.ToString(CultureInfo.InvariantCulture)} {element.Y.ToString(CultureInfo.InvariantCulture)})">""");
            if (element is PageLineElement line_annotation)
            {
                if (line_annotation is PagePolylineElement polyline_annotation)
                    append_svg_polyline_annotation(svg, polyline_annotation);
                else
                    append_svg_line_annotation(svg, line_annotation);
                svg.AppendLine("</g>");
                continue;
            }
            if (element is PageTextElement text_annotation)
            {
                append_svg_text_annotation(svg, text_annotation);
                svg.AppendLine("</g>");
                continue;
            }
            svg.AppendLine($"""<rect width="{element.Width.ToString(CultureInfo.InvariantCulture)}" height="{element.Height.ToString(CultureInfo.InvariantCulture)}" fill="white"/>""");
            if (element.ElementKind == PageElementKind.FlowPlot)
            {
                append_svg_plot_image(svg, element);
                if (element.PlotMode == PlotMode.Contour)
                    append_svg_contours(svg, element);
                append_svg_axes(svg, element);
                append_svg_centered_text(svg, element.Title, new Rect(0, 0, element.Width, title_space), Colors.Black, bolded: true);
                if (element.ShowGates)
                    append_svg_gates(svg, element);
            }
            else if (element is PlatformPlotElement platform_plot)
            {
                append_svg_platform_plot(svg, platform_plot);
            }
            else if (element is PlatformStatisticTableElement platform_table)
            {
                append_svg_platform_statistic_table(svg, platform_table);
            }
            else if (element is StatisticTableElement statistic_table)
            {
                append_svg_statistic_table(svg, statistic_table);
            }
            else
            {
                append_svg_element_bitmap(svg, element);
            }
            svg.AppendLine("</g>");
        }
        svg.AppendLine("</svg>");
        return svg.ToString();
    }

    private static void append_svg_line_annotation(StringBuilder svg, PageLineElement element)
    {
        var (absolute_start, absolute_end) = line_endpoints(element);
        var start = absolute_start - new Vector(element.X, element.Y);
        var end = absolute_end - new Vector(element.X, element.Y);
        string color = svg_color(element.Color);
        string dash = element.StrokeStyle switch
        {
            PageLineStrokeStyle.Dash => " stroke-dasharray=\"8 5\"",
            PageLineStrokeStyle.Dot => " stroke-dasharray=\"2 4\"",
            PageLineStrokeStyle.DashDot => " stroke-dasharray=\"8 4 2 4\"",
            _ => ""
        };
        if (try_line_shaft(start, end, element.StartEndStyle, element.EndEndStyle, element.StrokeWidth, out var shaft_start, out var shaft_end))
            svg.AppendLine($"""<line x1="{svg_number(shaft_start.X)}" y1="{svg_number(shaft_start.Y)}" x2="{svg_number(shaft_end.X)}" y2="{svg_number(shaft_end.Y)}" stroke="{color}" stroke-opacity="{svg_opacity(element.Color)}" stroke-width="{svg_number(element.StrokeWidth)}" stroke-linecap="round"{dash}/>""");
        append_svg_line_end(svg, start, end, element.StartEndStyle, element.StrokeWidth, element.Color);
        append_svg_line_end(svg, end, start, element.EndEndStyle, element.StrokeWidth, element.Color);
    }

    private static void append_svg_polyline_annotation(StringBuilder svg, PagePolylineElement element)
    {
        if (element.Vertices.Count < 2)
            return;
        string color = svg_color(element.Color);
        string dash = element.StrokeStyle switch
        {
            PageLineStrokeStyle.Dash => " stroke-dasharray=\"8 5\"",
            PageLineStrokeStyle.Dot => " stroke-dasharray=\"2 4\"",
            PageLineStrokeStyle.DashDot => " stroke-dasharray=\"8 4 2 4\"",
            _ => ""
        };
        var points = element.Vertices.Select(point => point - new Vector(element.X, element.Y)).ToArray();
        string point_text = string.Join(" ", points.Select(point => $"{svg_number(point.X)},{svg_number(point.Y)}"));
        svg.AppendLine($"<polyline points=\"{point_text}\" fill=\"none\" stroke=\"{color}\" stroke-opacity=\"{svg_opacity(element.Color)}\" stroke-width=\"{svg_number(element.StrokeWidth)}\" stroke-linecap=\"round\" stroke-linejoin=\"round\"{dash}/>");
        draw_svg_polyline_end(svg, points[0], points[1], element.StartEndStyle, element.StrokeWidth, element.Color);
        draw_svg_polyline_end(svg, points[^1], points[^2], element.EndEndStyle, element.StrokeWidth, element.Color);
    }

    private static void draw_svg_polyline_end(StringBuilder svg, Point tip, Point neighbor, PageLineEndStyle style, double stroke_width, Color color) =>
        append_svg_line_end(svg, tip, neighbor, style, stroke_width, color);

    private static void append_svg_line_end(StringBuilder svg, Point tip, Point other, PageLineEndStyle style, double stroke_width, Color color)
    {
        if (style == PageLineEndStyle.None)
            return;

        var direction = tip - other;
        double length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
        if (length < 0.01)
            return;
        var unit = direction / length;
        var normal = new Vector(-unit.Y, unit.X);
        double size = line_end_size(stroke_width);
        string fill = $"fill=\"{svg_color(color)}\" fill-opacity=\"{svg_opacity(color)}\"";
        if (style == PageLineEndStyle.Circle)
        {
            svg.AppendLine($"<circle cx=\"{svg_number(tip.X)}\" cy=\"{svg_number(tip.Y)}\" r=\"{svg_number(size * 0.42)}\" {fill}/>");
            return;
        }

        Point[] points = line_end_polygon(tip, unit, normal, style, stroke_width, size);
        string point_text = string.Join(" ", points.Select(point => $"{svg_number(point.X)},{svg_number(point.Y)}"));
        svg.AppendLine($"<polygon points=\"{point_text}\" {fill}/>");
    }

    private static void append_svg_text_annotation(StringBuilder svg, PageTextElement element)
    {
        string id = $"clip-{element.Id:N}";
        string weight = element.FontWeight switch
        {
            PageTextWeight.Light => "300",
            PageTextWeight.Medium => "500",
            PageTextWeight.SemiBold => "600",
            PageTextWeight.Bold => "700",
            PageTextWeight.Black => "900",
            _ => "400"
        };
        svg.AppendLine($"""<defs><clipPath id="{id}"><rect width="{svg_number(element.Width)}" height="{svg_number(element.Height)}"/></clipPath></defs>""");
        svg.AppendLine($"""<text clip-path="url(#{id})" xml:space="preserve" font-family="{escape_xml(element.FontFamily)}" font-size="{svg_number(element.FontSize)}" font-weight="{weight}" fill="{svg_color(element.Color)}" fill-opacity="{svg_opacity(element.Color)}">""");
        var content_bounds = text_annotation_bounds(new Rect(0, 0, element.Width, element.Height));
        using var text_layout = text_layout_annotation(element, content_bounds);
        double line_top = content_bounds.Top;
        foreach (var line in text_layout.TextLines)
        {
            int start = Math.Clamp(line.FirstTextSourceIndex, 0, element.Text.Length);
            int length = Math.Clamp(line.Length - line.NewLineLength, 0, element.Text.Length - start);
            string text = element.Text.Substring(start, length);
            if (line.HasCollapsed && !text.EndsWith('…'))
                text = text.TrimEnd() + "…";
            svg.AppendLine($"<tspan x=\"{svg_number(content_bounds.Left)}\" y=\"{svg_number(line_top + line.Baseline)}\">{escape_xml(text)}</tspan>");
            line_top += line.Height;
        }
        svg.AppendLine("</text>");
    }

    private static string svg_color(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    private static string svg_opacity(Color color) => (color.A / 255.0).ToString("0.###", CultureInfo.InvariantCulture);
    private static string svg_number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private void draw_page_element(DrawingContext context, PagePlotElement element)
    {
        if (element is PagePolylineElement polyline)
        {
            draw_polyline_annotation(context, polyline);
            return;
        }
        if (element is PageLineElement line)
        {
            draw_line_annotation(context, line);
            return;
        }
        if (element is PageTextElement text)
        {
            draw_text_annotation(context, text);
            return;
        }

        var bounds = element.Bounds;
        var bitmap = get_element_bitmap(element);
        context.DrawImage(bitmap, sourceRect: new(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), destRect: bounds);
    }

    private void draw_annotation_preview(DrawingContext context)
    {
        if (drawing_polyline)
        {
            var points = polyline_vertices.Append(annotation_end_page).ToArray();
            if (points.Length > 1)
            {
                var pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotTheme4")), 2, DashStyle.Dash, PenLineCap.Round);
                for (int index = 1; index < points.Length; index++)
                    context.DrawLine(pen, points[index - 1], points[index]);
            }
            return;
        }
        if (ActiveTool == PageEditorTool.Line)
        {
            var pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotTheme4")), 2, DashStyle.Dash);
            context.DrawLine(pen, annotation_start_page, annotation_end_page);
            return;
        }

        if (ActiveTool == PageEditorTool.Text)
        {
            var preview = make_rect(annotation_start_page, annotation_end_page);
            if (preview.Width < 24 || preview.Height < 16)
                preview = new Rect(annotation_start_page, new Size(220, 48));
            var pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotTheme4")), 1, DashStyle.Dash);
            context.DrawRectangle(null, pen, preview);
        }
    }

    private static void draw_line_annotation(DrawingContext context, PageLineElement element)
    {
        var (start, end) = line_endpoints(element);
        var brush = new SolidColorBrush(element.Color);
        var pen = new Pen(brush, element.StrokeWidth, line_dash_style(element.StrokeStyle), lineCap: PenLineCap.Round);
        if (try_line_shaft(start, end, element.StartEndStyle, element.EndEndStyle, element.StrokeWidth, out var shaft_start, out var shaft_end))
            context.DrawLine(pen, shaft_start, shaft_end);
        draw_line_end(context, start, end, element.StartEndStyle, element.StrokeWidth, brush);
        draw_line_end(context, end, start, element.EndEndStyle, element.StrokeWidth, brush);
    }

    private static void draw_polyline_annotation(DrawingContext context, PagePolylineElement element)
    {
        if (element.Vertices.Count < 2)
            return;
        var brush = new SolidColorBrush(element.Color);
        var pen = new Pen(brush, element.StrokeWidth, line_dash_style(element.StrokeStyle), PenLineCap.Round, PenLineJoin.Round);
        for (int index = 1; index < element.Vertices.Count; index++)
            context.DrawLine(pen, element.Vertices[index - 1], element.Vertices[index]);
        draw_line_end(context, element.Vertices[0], element.Vertices[1], element.StartEndStyle, element.StrokeWidth, brush);
        draw_line_end(context, element.Vertices[^1], element.Vertices[^2], element.EndEndStyle, element.StrokeWidth, brush);
    }

    private static void draw_text_annotation(DrawingContext context, PageTextElement element)
    {
        var bounds = element.Bounds;
        var content_bounds = text_annotation_bounds(bounds);
        using var text_layout = text_layout_annotation(element, content_bounds);
        using (context.PushClip(bounds))
            text_layout.Draw(context, content_bounds.TopLeft);
    }

    private static Rect text_annotation_bounds(Rect bounds) =>
        new(
            bounds.X + text_annotation_padding,
            bounds.Y + text_annotation_padding,
            Math.Max(1, bounds.Width - text_annotation_padding * 2),
            Math.Max(1, bounds.Height - text_annotation_padding * 2));

    private static TextLayout text_layout_annotation(PageTextElement element, Rect bounds) =>
        new(
            element.Text,
            new Typeface(annotation_font_family(element.FontFamily), FontStyle.Normal, annotation_font_weight(element.FontWeight)),
            element.FontSize,
            new SolidColorBrush(element.Color),
            textWrapping: TextWrapping.Wrap,
            textTrimming: TextTrimming.CharacterEllipsis,
            maxWidth: Math.Max(1, bounds.Width),
            maxHeight: Math.Max(1, bounds.Height),
            lineHeight: element.FontSize * element.LineHeightRatio);

    private static (Point Start, Point End) line_endpoints(PageLineElement element)
    {
        var bounds = element.Bounds;
        bool horizontal = bounds.Height <= 8.1;
        bool vertical = bounds.Width <= 8.1;
        double start_x = vertical ? bounds.Center.X : element.StartAtMinimumX ? bounds.Left : bounds.Right;
        double end_x = vertical ? bounds.Center.X : element.StartAtMinimumX ? bounds.Right : bounds.Left;
        double start_y = horizontal ? bounds.Center.Y : element.StartAtMinimumY ? bounds.Top : bounds.Bottom;
        double end_y = horizontal ? bounds.Center.Y : element.StartAtMinimumY ? bounds.Bottom : bounds.Top;
        return (new Point(start_x, start_y), new Point(end_x, end_y));
    }

    private static IDashStyle? line_dash_style(PageLineStrokeStyle style) => style switch
    {
        PageLineStrokeStyle.Dash => DashStyle.Dash,
        PageLineStrokeStyle.Dot => DashStyle.Dot,
        PageLineStrokeStyle.DashDot => DashStyle.DashDot,
        _ => null
    };

    private static bool try_line_shaft(
        Point start,
        Point end,
        PageLineEndStyle start_style,
        PageLineEndStyle end_style,
        double stroke_width,
        out Point shaft_start,
        out Point shaft_end)
    {
        var direction = end - start;
        double length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
        if (length < 0.01)
        {
            shaft_start = start;
            shaft_end = end;
            return false;
        }

        var unit = direction / length;
        double start_inset = line_end_inset(start_style, stroke_width);
        double end_inset = line_end_inset(end_style, stroke_width);
        if (start_inset + end_inset >= length)
        {
            shaft_start = start + unit * (length / 2);
            shaft_end = shaft_start;
            return false;
        }

        shaft_start = start + unit * start_inset;
        shaft_end = end - unit * end_inset;
        return true;
    }

    private static double line_end_inset(PageLineEndStyle style, double stroke_width)
    {
        if (style == PageLineEndStyle.None)
            return 0;
        double marker_depth = style switch
        {
            PageLineEndStyle.Circle => line_end_size(stroke_width) * 0.42,
            PageLineEndStyle.Arrow => line_end_size(stroke_width) + arrow_connector_length(stroke_width),
            _ => line_end_size(stroke_width)
        };
        // The arrow owns a shaft-width connector. Center the round line cap on
        // its outer edge so antialiasing cannot leave a pinched, one-pixel neck.
        return style == PageLineEndStyle.Arrow ? marker_depth : marker_depth + stroke_width / 2;
    }

    private static double line_end_size(double stroke_width) => Math.Max(7, stroke_width * 3.5);
    private static double arrow_connector_length(double stroke_width) => Math.Max(3, stroke_width * 1.25);

    private static Point[] line_end_polygon(
        Point tip,
        Vector unit,
        Vector normal,
        PageLineEndStyle style,
        double stroke_width,
        double size)
    {
        if (style == PageLineEndStyle.Diamond)
            return [tip, tip - unit * size * 0.5 + normal * size * 0.38, tip - unit * size, tip - unit * size * 0.5 - normal * size * 0.38];

        var arrow_base = tip - unit * size;
        var connector_end = arrow_base - unit * arrow_connector_length(stroke_width);
        var shaft_half_width = normal * (stroke_width / 2);
        return
        [
            tip,
            arrow_base + normal * size * 0.48,
            arrow_base + shaft_half_width,
            connector_end + shaft_half_width,
            connector_end - shaft_half_width,
            arrow_base - shaft_half_width,
            arrow_base - normal * size * 0.48
        ];
    }

    private static void draw_line_end(DrawingContext context, Point tip, Point other, PageLineEndStyle style, double stroke_width, IBrush brush)
    {
        if (style == PageLineEndStyle.None)
            return;
        var direction = tip - other;
        double length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
        if (length < 0.01)
            return;
        var unit = direction / length;
        var normal = new Vector(-unit.Y, unit.X);
        double size = line_end_size(stroke_width);
        if (style == PageLineEndStyle.Circle)
        {
            context.DrawEllipse(brush, null, tip, size * 0.42, size * 0.42);
            return;
        }

        var geometry = new StreamGeometry();
        using var path = geometry.Open();
        var points = line_end_polygon(tip, unit, normal, style, stroke_width, size);
        path.BeginFigure(points[0], true);
        foreach (var point in points.Skip(1))
            path.LineTo(point);
        path.EndFigure(true);
        context.DrawGeometry(brush, null, geometry);
    }

    private static FontFamily annotation_font_family(string value)
    {
        try
        {
            return FontFamily.Parse(value);
        }
        catch
        {
            return FontFamily.Default;
        }
    }

    private static FontWeight annotation_font_weight(PageTextWeight value) => value switch
    {
        PageTextWeight.Light => FontWeight.Light,
        PageTextWeight.Medium => FontWeight.Medium,
        PageTextWeight.SemiBold => FontWeight.SemiBold,
        PageTextWeight.Bold => FontWeight.Bold,
        PageTextWeight.Black => FontWeight.Black,
        _ => FontWeight.Normal
    };

    private static void draw_selection_border(DrawingContext context, PagePlotElement element)
    {
        var selection_pen = new Pen(Brushes.Black, 1, DashStyle.Dot, PenLineCap.Round);
        if (element is PagePolylineElement polyline)
        {
            for (int index = 1; index < polyline.Vertices.Count; index++)
                context.DrawLine(selection_pen, polyline.Vertices[index - 1], polyline.Vertices[index]);
            return;
        }
        context.DrawRectangle(null, selection_pen, element.Bounds);
    }

    private static void draw_resize_grips(DrawingContext context, PagePlotElement element)
    {
        var grip_pen = new Pen(Brushes.Black, 1);
        if (element is PagePolylineElement polyline)
        {
            foreach (var vertex in polyline.Vertices)
                context.DrawRectangle(Brushes.White, grip_pen, new Rect(vertex.X - 3.5, vertex.Y - 3.5, 7, 7));
            return;
        }
        foreach (var handle in resize_handle_rects(element))
            context.DrawRectangle(Brushes.White, grip_pen, handle);
    }

    private void draw_page_element_content(DrawingContext context, PagePlotElement element, Rect bounds)
    {
        context.FillRectangle(Brushes.White, bounds);
        if (element is PlatformPlotElement platform_plot)
        {
            draw_platform_plot(context, platform_plot, bounds);
            return;
        }
        if (element is PlatformStatisticTableElement platform_table)
        {
            draw_platform_statistic_table(context, platform_table, bounds);
            return;
        }
        if (element is PopulationHierarchyElement population_hierarchy)
        {
            draw_population_hierarchy(context, population_hierarchy, bounds);
            return;
        }
        if (element is StatisticTableElement statistic_table)
        {
            draw_statistic_table(context, statistic_table, bounds);
            return;
        }

        var plot_rect = plot_rect_for(bounds, element.ShowTickLabels);
        context.FillRectangle(Brushes.White, plot_rect);
        if (element.ShowGridlines)
            draw_grid(context, element, plot_rect);

        var plot_bitmap = get_plot_bitmap(element);
        if (plot_bitmap is not null)
            context.DrawImage(plot_bitmap, plot_rect);
        if (element.PlotMode == PlotMode.Contour)
            draw_contours(context, element, plot_rect);

        draw_axes(context, element, bounds, plot_rect);
        if (element.ShowGates)
            draw_gates(context, element, plot_rect);
        draw_centered_text_in_band(
            context,
            element.Title,
            new Rect(bounds.Left, bounds.Top, bounds.Width, title_space),
            Colors.Black,
            bolded: true);
    }

    private void draw_platform_plot(DrawingContext context, PlatformPlotElement element, Rect bounds)
    {
        draw_centered_text_in_band(context, element.Title, new Rect(bounds.Left, bounds.Top, bounds.Width, title_space), Colors.Black, bolded: true);
        bool is_ridgeline = element.Platform is IntensityComparisonPlatform;
        var plot_rect = plot_rect_for(bounds, element.ShowTickLabels, has_y_tick_labels: !is_ridgeline);
        var presentation = element.Platform is null
            ? PlatformPresentation.Empty
            : PlatformCatalog.Get(element.Platform.Kind).CreatePresentation(element.Platform);
        var document = !string.IsNullOrWhiteSpace(element.OutputKey)
            ? presentation.Plot(element.OutputKey)
            : presentation.Plots.FirstOrDefault();
        if (element.Platform is ClusterPlatform)
        {
            ClusterHeatmapView.Draw(context, new Rect(bounds.Left, bounds.Top + title_space, bounds.Width,
                Math.Max(1, bounds.Height - title_space)), document?.Heatmap, layout_typeface(), layout_font_size, Colors.Black);
            return;
        }
        if (is_ridgeline)
        {
            IntensityRidgelineView.Draw(context, bounds, document, Colors.Black,
                layout_typeface(), layout_font_size, element.ShowTickLabels, element.ShowGridlines, layout_frame: plot_rect);
            draw_centered_text_in_band(context, document?.XLabel ?? "Intensity",
                new Rect(plot_rect.Left, bounds.Bottom - bottom_axis_label_space, plot_rect.Width, bottom_axis_label_space), Colors.Black);
            draw_vertical_centered_text(context, "Fluorescence Distribution",
                new Point(bounds.Left + left_axis_label_space / 2, plot_rect.Center.Y), Colors.Black,
                draw_glyph_geometry: true);
            return;
        }
        if (document is null || !document.Series.Any(item => item.X.Length > 0 && item.Y.Length > 0))
        {
            draw_centered_text_in_band(context, "No platform plot data", plot_rect, Colors.Gray, bolded: false);
            return;
        }

        var points = document.Series
            .SelectMany(item => item.X.Zip(item.Y).Where(pair => double.IsFinite(pair.First) && double.IsFinite(pair.Second)))
            .ToArray();
        if (points.Length == 0)
        {
            draw_centered_text_in_band(context, "No platform plot data", plot_rect, Colors.Gray, bolded: false);
            return;
        }

        double transformed_min_x = document.XScale.Transform(document.Minimum);
        double transformed_max_x = document.XScale.Transform(document.Maximum);
        if (!double.IsFinite(transformed_min_x) ||
            !double.IsFinite(transformed_max_x) ||
            transformed_max_x <= transformed_min_x)
        {
            draw_centered_text_in_band(context, "No platform plot data", plot_rect, Colors.Gray, bolded: false);
            return;
        }

        double min_y = Math.Min(0, points.Min(item => item.Second));
        double max_y = points.Max(item => item.Second);
        if (max_y <= min_y) max_y = min_y + 1;
        max_y *= 1.08;

        draw_platform_axes_and_grid(context, element, document, bounds, plot_rect, transformed_min_x, transformed_max_x, min_y, max_y);

        using (context.PushClip(plot_rect))
        {
            foreach (var plot in document.Series)
            {
                int count = Math.Min(plot.X.Length, plot.Y.Length);
                var pen = platform_plot_pen(plot);
                var curve_points = new List<Point>(count);
                for (int index = 0; index < count; index++)
                {
                    if (!double.IsFinite(plot.X[index]) || !double.IsFinite(plot.Y[index]))
                        continue;
                    double transformed_x = document.XScale.Transform(plot.X[index]);
                    if (!double.IsFinite(transformed_x))
                        continue;
                    double x = plot_rect.Left + (transformed_x - transformed_min_x) / (transformed_max_x - transformed_min_x) * plot_rect.Width;
                    double y = plot_rect.Bottom - (Math.Max(0, plot.Y[index]) - min_y) / (max_y - min_y) * plot_rect.Height;
                    curve_points.Add(new Point(x, y));
                }
                if (curve_points.Count < 2)
                    continue;
                if (plot.Role == PlatformSeriesRole.Component && element.Platform is not null && platform_fill_components(element.Platform))
                {
                    var geometry = new StreamGeometry();
                    using (var path = geometry.Open())
                    {
                        path.BeginFigure(new Point(curve_points[0].X, plot_rect.Bottom), true);
                        foreach (var point in curve_points)
                            path.LineTo(point);
                        path.LineTo(new Point(curve_points[^1].X, plot_rect.Bottom));
                        path.EndFigure(true);
                    }
                    Color color = platform_plot_color(plot);
                    context.DrawGeometry(new SolidColorBrush(Color.FromArgb(30, color.R, color.G, color.B)), null, geometry);
                }
                for (int index = 1; index < curve_points.Count; index++)
                    context.DrawLine(pen, curve_points[index - 1], curve_points[index]);
            }
        }
    }

    private void draw_platform_statistic_table(DrawingContext context, PlatformStatisticTableElement element, Rect bounds)
    {
        var (columns, rows, colors) = platform_statistic_table_data(element.Platform, element.OutputKey);
        var table = table_rect_for(bounds);
        var defaults = table_column_widths(columns, rows, table.Width);
        var visible_layouts = element.EnsureColumnLayouts(columns, defaults)
            .Where(layout => layout.IsVisible && layout.SourceIndex >= 0 && layout.SourceIndex < columns.Length)
            .OrderBy(layout => layout.SourceIndex)
            .ToArray();
        if (visible_layouts.Length == 0)
            return;

        var visible_columns = visible_layouts.Select(layout => columns[layout.SourceIndex]).ToArray();
        var visible_rows = rows
            .Select(row => visible_layouts.Select(layout => layout.SourceIndex < row.Length ? row[layout.SourceIndex] : "").ToArray())
            .ToArray();
        int color_marker_column = Array.FindIndex(visible_layouts, layout => layout.SourceIndex == 0);
        draw_table(
            context,
            bounds,
            element.Title,
            visible_columns,
            visible_rows,
            colors,
            visible_layouts.Select(layout => layout.Width).ToArray(),
            color_marker_column);
    }

    private void draw_statistic_table(DrawingContext context, StatisticTableElement element, Rect bounds)
    {
        var columns = new[] { "Sample" }.Concat(element.Columns.Select(column => column.Title)).ToArray();
        var group = element.Group ?? element.Columns.Select(column => column.Group).FirstOrDefault(item => item is not null);
        var rows = group is null
            ? Array.Empty<string[]>()
            : group.Samples.Select(sample => statistic_table_row(sample, element.Columns)).ToArray();
        draw_table(context, bounds, element.Title, columns, rows, null);
    }

    private void draw_population_hierarchy(DrawingContext context, PopulationHierarchyElement element, Rect bounds)
    {
        draw_centered_text_in_band(context, element.Title, new Rect(bounds.Left, bounds.Top, bounds.Width, title_space), Colors.Black, bolded: true);
        var table = table_rect_for(bounds);
        var rows = population_hierarchy_rows(element);
        double numeric_width = Math.Clamp(table.Width * 0.17, 58, 82);
        double population_width = Math.Max(130, table.Width - numeric_width * 3);
        double[] widths = [population_width, numeric_width, numeric_width, numeric_width];
        string[] headers = ["Population", "#Events", "%Parent", "%Total"];
        var border_pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText4")), 0.8);
        var connector_pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText5")), 0.8, DashStyle.Dot);
        var header_brush = new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText2"));
        var alternate_brush = new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText1"));

        using (context.PushClip(table))
        {
            double left = table.Left;
            for (int column = 0; column < headers.Length; column++)
            {
                var cell = new Rect(left, table.Top, widths[column], table_row_height);
                context.FillRectangle(header_brush, cell);
                context.DrawRectangle(null, border_pen, cell);
                draw_table_cell_text(context, headers[column], cell, 5, bolded: true);
                left += widths[column];
            }

            int visible_rows = Math.Min(rows.Count, Math.Max(0, (int)((table.Height - table_row_height) / table_row_height)));
            for (int row_index = 0; row_index < visible_rows; row_index++)
            {
                var row = rows[row_index];
                double top = table.Top + (row_index + 1) * table_row_height;
                if (row_index % 2 == 1)
                    context.FillRectangle(alternate_brush, new Rect(table.Left, top, widths.Sum(), table_row_height));

                var population_cell = new Rect(table.Left, top, population_width, table_row_height);
                context.DrawRectangle(null, border_pen, population_cell);
                double indent = row.Depth * 15;
                if (row.Depth > 0)
                {
                    double connector_x = population_cell.Left + 12 + indent - 8;
                    context.DrawLine(connector_pen, new Point(connector_x, population_cell.Top), new Point(connector_x, population_cell.Center.Y));
                    context.DrawLine(connector_pen, new Point(connector_x, population_cell.Center.Y), new Point(connector_x + 7, population_cell.Center.Y));
                }
                context.DrawRectangle(new SolidColorBrush(row.Color), new Pen(Brushes.Black, 0.5),
                    new Rect(population_cell.Left + 7 + indent, population_cell.Top + 5, 11, 10));
                draw_table_cell_text(context, row.Name, population_cell, 23 + indent, bolded: false);

                string[] values = [row.Count.ToString("N0"), format_hierarchy_percent(row.ParentPercent), format_hierarchy_percent(row.TotalPercent)];
                left = population_cell.Right;
                for (int column = 0; column < values.Length; column++)
                {
                    var cell = new Rect(left, top, numeric_width, table_row_height);
                    context.DrawRectangle(null, border_pen, cell);
                    draw_right_aligned_table_text(context, values[column], cell);
                    left += numeric_width;
                }
            }
        }
    }

    private void draw_right_aligned_table_text(DrawingContext context, string text, Rect cell)
    {
        var formatted = create_table_cell_text(text, Math.Max(1, cell.Width - 10), bolded: false);
        context.DrawText(formatted, new Point(cell.Right - formatted.Width - 5, cell.Top + (cell.Height - formatted.Height) / 2));
    }

    private static string format_hierarchy_percent(double value) =>
        value.ToString(value >= 99.995 ? "0.0" : "0.##", CultureInfo.CurrentCulture);

    private static IReadOnlyList<PopulationHierarchyRow> population_hierarchy_rows(PopulationHierarchyElement element)
    {
        if (element.Group is not { } group)
            return [];
        var samples = element.SelectedSampleId is { } sample_id
            ? group.Samples.Where(sample => sample.Id == sample_id).ToArray()
            : group.Samples.ToArray();
        if (samples.Length == 0 && element.SelectedSampleId is not null)
            samples = group.Samples.ToArray();

        int total_count = samples.Sum(sample => sample.EventCount);
        var population_colors = CategoricalEmbeddingColors.Create(samples, "Populations", element.DotColor.Palette);
        var rows = new List<PopulationHierarchyRow>
        {
            new("All Events", 0, total_count, 100, 100, Colors.Black)
        };
        foreach (var gate in group.Gates)
            append_population_hierarchy_rows(rows, samples, gate, 1, total_count, total_count, population_colors);
        return rows;
    }

    private static void append_population_hierarchy_rows(
        ICollection<PopulationHierarchyRow> rows,
        IReadOnlyList<FlowSample> samples,
        GateDefinition gate,
        int depth,
        int parent_count,
        int total_count,
        IReadOnlyDictionary<string, Color> population_colors)
    {
        foreach (var region in gate.PopulationRegions)
        {
            int count = samples.Sum(sample => find_population(sample.Populations, gate, region)?.EventCount ?? 0);
            double parent_percent = parent_count == 0 ? 0 : count * 100.0 / parent_count;
            double total_percent = total_count == 0 ? 0 : count * 100.0 / total_count;
            string population_name = gate.PopulationName(region);
            rows.Add(new PopulationHierarchyRow(
                population_name,
                depth,
                count,
                parent_percent,
                total_percent,
                population_colors.TryGetValue(population_name, out var color) ? color : Colors.Black));
            foreach (var child in gate.Children.Where(item => item.ParentPopulationRegion == region))
                append_population_hierarchy_rows(rows, samples, child, depth + 1, count, total_count, population_colors);
        }
    }

    private sealed record PopulationHierarchyRow(
        string Name,
        int Depth,
        int Count,
        double ParentPercent,
        double TotalPercent,
        Color Color);

    private static string[] statistic_table_row(FlowSample sample, IReadOnlyList<StatisticTableColumn> columns)
    {
        var row = new List<string> { sample.Name };
        foreach (var column in columns)
        {
            if (column.Statistic is null)
            {
                row.Add("");
                continue;
            }

            if (column.Gate is not null)
            {
                var population = find_population(sample.Populations, column.Gate);
                var statistic = population?.Statistics.FirstOrDefault(item => statistic_matches_definition(item, column.Statistic));
                row.Add(statistic?.DisplayValue ?? "");
            }
            else
            {
                var all = Enumerable.Range(0, sample.EventCount).ToArray();
                row.Add(StatisticsCalculator.Calculate(sample, column.Statistic, all, all.Length, all.Length).DisplayValue);
            }
        }
        return row.ToArray();
    }

    private static bool statistic_matches_definition(StatisticResult result, StatisticDefinition definition) =>
        result.Kind == definition.Kind &&
        result.ChannelName == definition.ChannelName &&
        (definition.Kind != StatisticKind.Python ||
         (result.PythonSource == definition.PythonSource &&
          result.PythonCallableName == definition.PythonCallableName &&
          result.PythonParametersJson == definition.PythonParametersJson));

    private void draw_table(
        DrawingContext context,
        Rect bounds,
        string title,
        IReadOnlyList<string> columns,
        IReadOnlyList<string[]> rows,
        IReadOnlyList<Color?>? row_colors,
        IReadOnlyList<double>? requested_column_widths = null,
        int color_marker_column = -1)
    {
        draw_centered_text_in_band(context, title, new Rect(bounds.Left, bounds.Top, bounds.Width, title_space), Colors.Black, bolded: true);
        var table = table_rect_for(bounds);
        int column_count = Math.Max(1, columns.Count);
        var column_widths = requested_column_widths is not null && requested_column_widths.Count == column_count
            ? requested_column_widths.Select(width => Math.Clamp(width, 36, 600)).ToArray()
            : table_column_widths(columns, rows, table.Width);
        var border_pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText4")), 0.8);
        var header_brush = new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText2"));
        var alternate_brush = new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText1"));
        var table_width = column_widths.Sum();
        using (context.PushClip(table))
        {
            context.DrawRectangle(null, border_pen, new Rect(table.Left, table.Top, table_width, Math.Min(table.Height, table_row_height * (rows.Count + 1))));
            double left = table.Left;
            for (int column = 0; column < column_count; column++)
            {
                var cell = new Rect(left, table.Top, column_widths[column], table_row_height);
                context.FillRectangle(header_brush, cell);
                context.DrawRectangle(null, border_pen, cell);
                draw_table_cell_text(context, columns[column], cell, 5, bolded: true);
                left += column_widths[column];
            }

            int visible_rows = Math.Min(rows.Count, Math.Max(0, (int)((table.Height - table_row_height) / table_row_height)));
            for (int row = 0; row < visible_rows; row++)
            {
                left = table.Left;
                if (row % 2 == 1)
                    context.FillRectangle(alternate_brush, new Rect(table.Left, table.Top + (row + 1) * table_row_height, table_width, table_row_height));
                for (int column = 0; column < column_count; column++)
                {
                    var cell = new Rect(left, table.Top + (row + 1) * table_row_height, column_widths[column], table_row_height);
                    context.DrawRectangle(null, border_pen, cell);
                    string value = column < rows[row].Length ? rows[row][column] : "";
                    bool has_marker = column == color_marker_column &&
                                      row_colors is not null &&
                                      row < row_colors.Count &&
                                      row_colors[row].HasValue;
                    if (has_marker && row_colors![row] is { } color)
                        context.DrawRectangle(new SolidColorBrush(color), null, new Rect(cell.Left + 6, cell.Top + 5, 12, 10), 2);
                    draw_table_cell_text(context, value, cell, has_marker ? 24 : 5, bolded: false);
                    left += column_widths[column];
                }
            }
        }
    }

    private void draw_table_cell_text(DrawingContext context, string text, Rect cell, double left_padding, bool bolded)
    {
        double available_width = cell.Width - left_padding - 5;
        if (available_width <= 1)
            return;

        var formatted = create_table_cell_text(text, available_width, bolded);
        double top = cell.Top + (cell.Height - formatted.Height) / 2;
        context.DrawText(formatted, new Point(cell.Left + left_padding, top));
    }

    private static FormattedText create_table_cell_text(string text, double available_width, bool bolded)
    {
        string single_line_text = text.ReplaceLineEndings(" ");
        var formatted = create_formatted_text(single_line_text, Colors.Black, bolded);
        if (formatted.Width <= available_width)
            return formatted;

        const string ellipsis = "…";
        int[] text_element_starts = StringInfo.ParseCombiningCharacters(single_line_text);
        int minimum_count = 0;
        int maximum_count = text_element_starts.Length;
        while (minimum_count < maximum_count)
        {
            int candidate_count = (minimum_count + maximum_count + 1) / 2;
            int candidate_length = candidate_count < text_element_starts.Length
                ? text_element_starts[candidate_count]
                : single_line_text.Length;
            string candidate = single_line_text[..candidate_length].TrimEnd() + ellipsis;
            if (text_width(candidate, bolded) <= available_width)
                minimum_count = candidate_count;
            else
                maximum_count = candidate_count - 1;
        }

        int fitted_length = minimum_count < text_element_starts.Length
            ? text_element_starts[minimum_count]
            : single_line_text.Length;
        string fitted_text = single_line_text[..fitted_length].TrimEnd() + ellipsis;
        return create_formatted_text(fitted_text, Colors.Black, bolded);
    }

    private static Rect table_rect_for(Rect bounds) =>
        new(bounds.Left + 10, bounds.Top + title_space, Math.Max(1, bounds.Width - 20), Math.Max(1, bounds.Height - title_space - 10));

    private void draw_platform_axes_and_grid(
        DrawingContext context,
        PlatformPlotElement element,
        PlatformPlotDocument document,
        Rect bounds,
        Rect plot_rect,
        double transformed_min_x,
        double transformed_max_x,
        double min_y,
        double max_y)
    {
        var spine_pen = new Pen(Brushes.Black, 1);
        var major_pen = new Pen(Brushes.Black, 1);
        var minor_pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotBorder3")), 0.8);
        var major_grid_pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText3")), 0.8);
        var minor_grid_pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText1")), 0.6);
        var minor_y_ticks = platform_y_ticks(min_y, max_y, major: false).ToArray();
        var major_y_ticks = platform_y_ticks(min_y, max_y, major: true).ToArray();
        double y_tick_interval = tick_interval(major_y_ticks, max_y - min_y);

        foreach (double tick in minor_y_ticks)
        {
            double y = plot_rect.Bottom - (tick - min_y) / (max_y - min_y) * plot_rect.Height;
            if (element.ShowGridlines)
                context.DrawLine(minor_grid_pen, new Point(plot_rect.Left, y), new Point(plot_rect.Right, y));
            context.DrawLine(minor_pen, new Point(plot_rect.Left - 3, y), new Point(plot_rect.Left, y));
            context.DrawLine(minor_pen, new Point(plot_rect.Right, y), new Point(plot_rect.Right + 3, y));
        }
        foreach (double tick in major_y_ticks)
        {
            double y = plot_rect.Bottom - (tick - min_y) / (max_y - min_y) * plot_rect.Height;
            if (element.ShowGridlines)
                context.DrawLine(major_grid_pen, new Point(plot_rect.Left, y), new Point(plot_rect.Right, y));
            context.DrawLine(major_pen, new Point(plot_rect.Left - 5, y), new Point(plot_rect.Left, y));
            context.DrawLine(major_pen, new Point(plot_rect.Right, y), new Point(plot_rect.Right + 5, y));
            if (element.ShowTickLabels)
                draw_right_aligned_text(context, Configuration.FormatAxisValue(tick, y_tick_interval), new Point(plot_rect.Left - 7, y), Colors.Black);
        }

        foreach (var tick in platform_x_ticks(document, major: false))
        {
            double x = plot_rect.Left + (tick.Position - transformed_min_x) / (transformed_max_x - transformed_min_x) * plot_rect.Width;
            if (element.ShowGridlines)
                context.DrawLine(minor_grid_pen, new Point(x, plot_rect.Top), new Point(x, plot_rect.Bottom));
            context.DrawLine(minor_pen, new Point(x, plot_rect.Bottom), new Point(x, plot_rect.Bottom + 3));
            context.DrawLine(minor_pen, new Point(x, plot_rect.Top), new Point(x, plot_rect.Top - 3));
        }
        foreach (var tick in platform_x_ticks(document, major: true))
        {
            double x = plot_rect.Left + (tick.Position - transformed_min_x) / (transformed_max_x - transformed_min_x) * plot_rect.Width;
            if (element.ShowGridlines)
                context.DrawLine(major_grid_pen, new Point(x, plot_rect.Top), new Point(x, plot_rect.Bottom));
            context.DrawLine(major_pen, new Point(x, plot_rect.Bottom), new Point(x, plot_rect.Bottom + 5));
            context.DrawLine(major_pen, new Point(x, plot_rect.Top), new Point(x, plot_rect.Top - 5));
            if (element.ShowTickLabels)
                draw_centered_text(context, tick.Label, new Point(x, plot_rect.Bottom + 7), Colors.Black);
        }

        context.DrawRectangle(null, spine_pen, plot_rect);
        draw_centered_text_in_band(context, document.XLabel, new Rect(plot_rect.Left, bounds.Bottom - bottom_axis_label_space, plot_rect.Width, bottom_axis_label_space), Colors.Black);
        draw_vertical_centered_text(context, document.YLabel, new Point(bounds.Left + left_axis_label_space / 2, plot_rect.Top + plot_rect.Height / 2), Colors.Black);
    }

    private static IEnumerable<double> platform_y_ticks(double minimum, double maximum, bool major)
    {
        var axis = new AxisSettings { Minimum = minimum, Maximum = maximum, ScaleKind = CoordinateScaleKind.Linear };
        return major ? Configuration.MajorAxisTicks(axis) : Configuration.MinorAxisTicks(axis);
    }

    private static double tick_interval(IReadOnlyList<double> ticks, double fallback)
    {
        double interval = double.PositiveInfinity;
        for (int index = 1; index < ticks.Count; index++)
        {
            double difference = Math.Abs(ticks[index] - ticks[index - 1]);
            if (difference > 0 && double.IsFinite(difference))
                interval = Math.Min(interval, difference);
        }
        return double.IsFinite(interval) ? interval : Math.Abs(fallback);
    }

    private static IEnumerable<(double Position, string Label)> platform_x_ticks(PlatformPlotDocument document, bool major)
    {
        var axis = new AxisSettings
        {
            Minimum = document.Minimum,
            Maximum = document.Maximum,
            ScaleKind = document.XScale.Kind,
            ArcsinhCofactor = document.XScale.ArcsinhCofactor
        };
        var ticks = major ? Configuration.MajorAxisTicks(axis) : Configuration.MinorAxisTicks(axis);
        foreach (double raw in ticks)
        {
            if (raw < document.Minimum || raw > document.Maximum)
                continue;
            double transformed = document.XScale.Transform(raw);
            if (double.IsFinite(transformed))
                yield return (transformed, Configuration.FormatAxisValue(raw));
        }
    }

    private static Pen platform_plot_pen(PlatformPlotSeries series)
    {
        double thickness = series.Role == PlatformSeriesRole.Observed ? 2.4 : 1.1;
        return new Pen(new SolidColorBrush(platform_plot_color(series)), thickness);
    }

    private static Color platform_plot_color(PlatformPlotSeries series) =>
        PlatformPalette.ColorForIndex(series.SourceId >= 0 ? series.SourceId : 0);

    private (string[] Columns, string[][] Rows, Color?[] Colors) platform_statistic_table_data(Platform? platform, string output_key)
    {
        var table = platform is null
            ? null
            : PlatformCatalog.Get(platform.Kind).CreatePresentation(platform).Table(output_key) ??
              PlatformCatalog.Get(platform.Kind).CreatePresentation(platform).Tables.FirstOrDefault();
        if (platform is null || table is null)
        {
            var rows = platform?.PlatformStatistics.Select(item => new[] { item.Name, item.Value }).ToArray() ?? [];
            return (["Statistic", "Value"], rows, rows.Select(_ => (Color?)null).ToArray());
        }

        var rows_with_colors = table.Rows
            .Select(row => (Row: row, Color: platform_table_row_color(platform, row)))
            .ToArray();
        return (table.Columns.ToArray(), rows_with_colors.Select(item => item.Row).ToArray(), rows_with_colors.Select(item => item.Color).ToArray());
    }

    private static Color? platform_table_row_color(Platform platform, string[] row)
    {
        if (row.Length < 2)
            return null;
        for (int index = 0; index < platform.Populations.Count; index++)
        {
            var population = platform.Populations[index];
            if (!population.IsPlatformDropped)
                continue;
            bool population_matches = string.Equals(population.PopulationName, row[1], StringComparison.Ordinal) ||
                                      (!population.IsPopulation &&
                                       (string.Equals(population.SampleName, row[1], StringComparison.Ordinal) ||
                                        string.Equals("All events", row[1], StringComparison.OrdinalIgnoreCase)));
            if (!string.Equals(population.SampleName, row[0], StringComparison.Ordinal) || !population_matches)
                continue;
            int source_index = platform_source_index(platform, population);
            return PlatformPalette.ColorForIndex(source_index >= 0 ? source_index : index);
        }
        return null;
    }

    private static int platform_source_index(Platform platform, PlatformPopulationInput row)
    {
        for (int index = 0; index < platform.RowMap.Sources.Count; index++)
        {
            var source = platform.RowMap.Sources[index];
            if (source.GroupId == row.GroupId &&
                source.SampleId == row.SampleId &&
                source.GateId == row.GateId &&
                source.Region == row.Region)
                return index;
        }
        return -1;
    }

    private static int platform_smoothing_half_window(Platform platform) =>
        platform switch
        {
            UnivariatePlatform univariate => univariate.Smoothing.HalfWindow,
            _ => 0
        };

    private static bool platform_smoothing_enabled(Platform platform) =>
        platform switch
        {
            UnivariatePlatform univariate => univariate.Smoothing.Enabled,
            _ => false
        };

    private static bool platform_draw_model_sum(Platform platform) =>
        platform switch
        {
            CellCyclePlatform cell_cycle => cell_cycle.DrawModelSum,
            ProliferationPlatform proliferation => proliferation.DrawModelSum,
            _ => true
        };

    private static bool platform_draw_components(Platform platform) =>
        platform switch
        {
            CellCyclePlatform cell_cycle => cell_cycle.DrawComponents,
            ProliferationPlatform proliferation => proliferation.DrawComponents,
            _ => true
        };

    private static bool platform_fill_components(Platform platform) =>
        platform switch
        {
            CellCyclePlatform cell_cycle => cell_cycle.FillComponents,
            ProliferationPlatform proliferation => proliferation.FillComponents,
            _ => false
        };

    private bool table_column_boundary_at(Point point)
    {
        foreach (var element in PageElements.Reverse().OfType<PlatformStatisticTableElement>())
            if (element.Bounds.Contains(point) && try_table_column_boundary_at(element, point, out _, out _))
                return true;
        return false;
    }

    private bool try_table_column_boundary_at(
        PlatformStatisticTableElement element,
        Point point,
        out int source_index,
        out double column_width)
    {
        source_index = -1;
        column_width = 0;
        var table = table_rect_for(element.Bounds);
        var (_, rows, _) = platform_statistic_table_data(element.Platform, element.OutputKey);
        double rendered_height = Math.Min(table.Height, table_row_height * (rows.Length + 1));
        if (point.Y < table.Top || point.Y > table.Top + rendered_height)
            return false;

        double boundary = table.Left;
        foreach (var layout in EnsurePlatformTableColumnLayouts(element).Where(item => item.IsVisible).OrderBy(item => item.SourceIndex))
        {
            boundary += layout.Width;
            if (Math.Abs(point.X - boundary) > table_column_resize_tolerance)
                continue;
            source_index = layout.SourceIndex;
            column_width = layout.Width;
            return true;
        }
        return false;
    }

    private double[] table_column_widths(IReadOnlyList<string> columns, IReadOnlyList<string[]> rows, double minimum_total_width)
    {
        var widths = new double[Math.Max(1, columns.Count)];
        for (int column = 0; column < widths.Length; column++)
        {
            double width = column < columns.Count ? text_width(columns[column], bolded: true) + 18 : 50;
            foreach (var row in rows)
                if (column < row.Length)
                    width = Math.Max(width, text_width(row[column], bolded: false) + (column == 0 ? 34 : 18));
            widths[column] = Math.Clamp(width, 46, 190);
        }
        double total = widths.Sum();
        if (total < minimum_total_width && widths.Length > 0)
        {
            double extra = (minimum_total_width - total) / widths.Length;
            for (int index = 0; index < widths.Length; index++)
                widths[index] += extra;
        }
        return widths;
    }

    private static double text_width(string text, bool bolded)
    {
        var formatted = create_formatted_text(text, Colors.Black, bolded);
        return formatted.Width;
    }

    private RenderTargetBitmap get_element_bitmap(PagePlotElement element)
    {
        update_render_scale_from_visual_root();
        string key = element_bitmap_key(element);
        if (element_bitmap_cache.TryGetValue(element.Id, out var cached) && cached.Key == key)
            return cached.Bitmap;
        if (refreshing_element_ids.Contains(element.Id) &&
            element_bitmap_cache.TryGetValue(element.Id, out cached))
            return cached.Bitmap;

        int width = Math.Max(1, (int)Math.Ceiling(element.Width * render_scale));
        int height = Math.Max(1, (int)Math.Ceiling(element.Height * render_scale));
        var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        var visual = new ElementContentVisual(this, element, new Size(element.Width, element.Height), render_scale);
        var pixel_size = new Size(width, height);
        visual.Measure(pixel_size);
        visual.Arrange(new Rect(pixel_size));
        bitmap.Render(visual);
        element_bitmap_cache[element.Id] = (key, bitmap);
        return bitmap;
    }

    private void update_render_scale_from_visual_root()
    {
        if (!use_visual_root_render_scale)
            return;
        if (apply_rasterization_resolution)
            return;

        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        if (!double.IsFinite(scale) || scale <= 0)
            scale = 1;

        scale = Math.Round(scale, 3);
        if (Math.Abs(render_scale - scale) < 0.001)
            return;

        render_scale = scale;
        element_bitmap_cache.Clear();
    }

    private string element_bitmap_key(PagePlotElement element) =>
        string.Join("|",
            plot_bitmap_key(element),
            element.Size,
            element.Width,
            element.Height,
            element.Title,
            Configuration.Preferences.LayoutFontFamily,
            layout_font_size,
            platform_element_key(element),
            element.ShowTickLabels,
            element.ShowGridlines,
            element.ShowGates,
            element.ShowGateAnnotations,
            element.ShowGateAnnotationNames,
            axis_title(element, element.XAxis),
            axis_title(element, element.YAxis),
            element.XAxis.ChannelName,
            element.YAxis.ChannelName,
            element.DotColor.ChannelName,
            element.DotColor.Palette,
            element.DotColor.UseLogScale,
            element.DotColor.RangeMinimum,
            element.DotColor.RangeMaximum,
            render_scale.ToString("G6", CultureInfo.InvariantCulture));

    private static string platform_element_key(PagePlotElement element) =>
        element switch
        {
            PlatformPlotElement platform_plot when platform_plot.Platform is { } platform => string.Join("|",
                platform_plot.OutputKey,
                platform.Status,
                platform.Axis.Transform,
                platform.Axis.Minimum,
                platform.Axis.Maximum,
                platform.Axis.Logicle.T,
                platform.Axis.Logicle.W,
                platform.Axis.Logicle.M,
                platform.Axis.Logicle.A,
                (platform as IntensityComparisonPlatform)?.DisplayIntensityRange,
                platform_smoothing_half_window(platform),
                platform_smoothing_enabled(platform),
                string.Join(",", platform.SelectedFeatureNames),
                platform_draw_model_sum(platform),
                platform_draw_components(platform),
                platform_fill_components(platform),
                platform.RowMap.Count,
                platform.PlotSeries.Count,
                string.Join(";", platform.PlotSeries.Select(plot => $"{plot.Key}:{plot.X.Length}:{plot.Y.Length}:{plot.X.FirstOrDefault():G6}:{plot.Y.FirstOrDefault():G6}:{plot.X.LastOrDefault():G6}:{plot.Y.LastOrDefault():G6}")),
                platform.FitCurves.Count,
                string.Join(";", platform.FitCurves.Select(curve => $"{curve.Key}:{curve.Kind}:{curve.SourceId}:{curve.Normalizer:G6}:{string.Join(",", curve.Parameters.Select(value => value.ToString("G6", CultureInfo.InvariantCulture)))}")),
                string.Join(",", platform.Populations.Where(row => row.IsPlatformDropped).Select(row => row.IsSelected))),
            PlatformStatisticTableElement platform_table when platform_table.Platform is { } platform => string.Join("|",
                platform_table.OutputKey,
                string.Join(";", platform_table.ColumnLayouts
                    .OrderBy(layout => layout.SourceIndex)
                    .Select(layout => $"{layout.SourceIndex}:{layout.Name}:{layout.Width:G6}:{layout.IsVisible}")),
                platform.ResultTables.Count,
                string.Join(";", platform.ResultTables.Select(table => $"{table.Key}:{string.Join(",", table.Columns)}:{string.Join("/", table.Rows.Select(row => string.Join(",", row)))}")),
                platform.PlatformStatistics.Count,
                string.Join(";", platform.PlatformStatistics.Select(statistic => $"{statistic.Name}:{statistic.Value}"))),
            PopulationHierarchyElement hierarchy when hierarchy.Group is { } group => string.Join("|",
                hierarchy.SelectedSampleId,
                string.Join(";", group.Samples.Select(sample => $"{sample.Id}:{sample.EventCount}:{population_count_signature(sample.Populations)}"))),
            _ => ""
        };

    private static string population_count_signature(IEnumerable<PopulationResult> populations) =>
        string.Join(",", populations.Select(population =>
            $"{population.Gate.Id}:{population.Region}:{population.EventCount}[{population_count_signature(population.Children)}]"));

    private WriteableBitmap? create_density_bitmap(PagePlotElement element)
    {
        var grid = get_density_grid(element);
        if (grid is null)
            return null;

        int size = grid.Density.GetLength(0);
        var pixels = new byte[size * size * 4];
        if (element.PlotMode == PlotMode.Dotplot)
        {
            add_dotplot_pixels(pixels, grid.Density, grid.Colors, grid.TotalCount, element.DrawLargeDots, size);
            return create_bitmap(pixels, size);
        }

        var normalized = normalized_density_grid(grid.Density, grid.MaxDensity);
        if (element.PlotMode == PlotMode.Contour)
            return create_contour_bitmap(element, grid.Density, grid.TotalCount, normalized);

        if (element.PlotMode == PlotMode.Zebra)
            normalized = smooth_density(normalized, element.DensitySmoothing);
        if (element.PlotMode == PlotMode.Zebra && element.ShowOutlierPoints)
            add_dotplot_pixels(pixels, grid.Density, grid.Colors, grid.TotalCount, element.DrawLargeDots, size);

        for (int x = 0; x < size; x++)
        for (int y = 0; y < size; y++)
        {
            double value = normalized[x, y];
            if (value <= 0)
                continue;

            set_pixel(pixels, x, size - 1 - y, plot_color(value, element), size);
        }

        return create_bitmap(pixels, size);
    }

    private WriteableBitmap create_contour_bitmap(PagePlotElement element, int[,] density, int total_count, double[,] normalized)
    {
        int size = density.GetLength(0);
        var pixels = new byte[size * size * 4];
        if (element.ShowOutlierPoints)
            add_dotplot_pixels(pixels, density, null, total_count, element.DrawLargeDots, size);

        var smoothed = smooth_density(normalized, element.DensitySmoothing);
        double[] levels = contour_levels(element.ContourLevelCount);
        add_filled_contour_pixels(pixels, smoothed, levels, size);
        return create_bitmap(pixels, size);
    }

    private WriteableBitmap? get_plot_bitmap(PagePlotElement element)
    {
        string key = plot_bitmap_key(element);
        if (plot_bitmap_cache.TryGetValue(element.Id, out var cached) && cached.Key == key)
            return cached.Bitmap;
        if (refreshing_element_ids.Contains(element.Id) &&
            plot_bitmap_cache.TryGetValue(element.Id, out cached))
            return cached.Bitmap;

        var bitmap = element.IsHistogram ? create_histogram_bitmap(element) : create_density_bitmap(element);
        plot_bitmap_cache[element.Id] = (key, bitmap);
        return bitmap;
    }

    private static string plot_bitmap_key(PagePlotElement element) =>
        string.Join("|",
            element.IsHistogram,
            element.PlotMode,
            element.ShowOutlierPoints,
            element.DrawLargeDots,
            element.UsePseudocolor,
            element.ContourLevelCount,
            element.DensitySmoothing,
            element.DensityPalette,
            density_grid_key(element));

    private static string contour_geometry_key(PagePlotElement element) =>
        string.Join("|",
            density_grid_key(element),
            element.ContourLevelCount,
            element.DensitySmoothing);

    private DensityGrid? get_density_grid(PagePlotElement element)
    {
        string key = density_grid_key(element);
        if (density_grid_cache.TryGetValue(element.Id, out var cached) && cached.Key == key)
            return cached.Grid;
        if (refreshing_element_ids.Contains(element.Id) &&
            density_grid_cache.TryGetValue(element.Id, out cached))
            return cached.Grid;

        var grid = create_density_grid(element);
        density_grid_cache[element.Id] = (key, grid);
        return grid;
    }

    private void draw_contours(DrawingContext context, PagePlotElement element, Rect plot_rect)
    {
        var geometry = get_contour_geometry(element);
        if (geometry is null)
            return;

        var pen = new Pen(Brushes.Black, 1.1);
        foreach (var segment in geometry.Segments)
            context.DrawLine(pen, density_to_screen(segment.Start, plot_rect, geometry.Size), density_to_screen(segment.End, plot_rect, geometry.Size));
    }

    private ContourGeometry? get_contour_geometry(PagePlotElement element)
    {
        string key = contour_geometry_key(element);
        if (contour_geometry_cache.TryGetValue(element.Id, out var cached) && cached.Key == key)
            return cached.Geometry;
        if (refreshing_element_ids.Contains(element.Id) &&
            contour_geometry_cache.TryGetValue(element.Id, out cached))
            return cached.Geometry;

        var grid = get_density_grid(element);
        if (grid is null)
        {
            contour_geometry_cache[element.Id] = (key, null);
            return null;
        }

        var normalized = smooth_density(normalized_density_grid(grid.Density, grid.MaxDensity), element.DensitySmoothing);
        var segments = create_contour_segments(normalized, contour_levels(element.ContourLevelCount));
        var geometry = new ContourGeometry(segments, normalized.GetLength(0));
        contour_geometry_cache[element.Id] = (key, geometry);
        return geometry;
    }

    private static IReadOnlyList<ContourSegment> create_contour_segments(double[,] density, double[] levels)
    {
        var segments = new List<ContourSegment>();
        foreach (double level in levels)
            add_contour_level_segments(segments, density, level);
        return segments;
    }

    private static void add_contour_level_segments(List<ContourSegment> segments, double[,] density, double level)
    {
        int size = density.GetLength(0);
        for (int x = 0; x < size - 1; x++)
        for (int y = 0; y < size - 1; y++)
        {
            var points = contour_cell_points(density[x, y], density[x + 1, y], density[x + 1, y + 1], density[x, y + 1], x, y, level);
            for (int index = 0; index + 1 < points.Count; index += 2)
                segments.Add(new ContourSegment(points[index], points[index + 1]));
        }
    }

    private static Point density_to_screen(Point point, Rect plot_rect, int size) =>
        new(
            plot_rect.Left + point.X / (size - 1) * plot_rect.Width,
            plot_rect.Bottom - point.Y / (size - 1) * plot_rect.Height);

    private static string density_grid_key(PagePlotElement element) =>
        string.Join("|",
            element.IsHistogram,
            element.XAxis.ChannelName,
            element.XAxis.Minimum,
            element.XAxis.Maximum,
            element.XAxis.ScaleKind,
            element.XAxis.LogicleTopOfScale,
            element.XAxis.LogicleDecades,
            element.XAxis.LogicleLinearizationWidth,
            element.XAxis.LogicleNegativeDecades,
            element.XAxis.ArcsinhCofactor,
            element.YAxis.ChannelName,
            element.YAxis.Minimum,
            element.YAxis.Maximum,
            element.YAxis.ScaleKind,
            element.YAxis.LogicleTopOfScale,
            element.YAxis.LogicleDecades,
            element.YAxis.LogicleLinearizationWidth,
            element.YAxis.LogicleNegativeDecades,
            element.YAxis.ArcsinhCofactor,
            should_color_dots(element) ? element.DotColor.ChannelName : "",
            should_color_dots(element) ? element.DotColor.UseLogScale : false,
            element.Sample?.Id,
            element.Gate?.Id,
            element.UsesPopulation,
            element.PopulationRegion);

    private WriteableBitmap? create_histogram_bitmap(PagePlotElement element)
    {
        var samples = resolve_samples(element).ToArray();
        if (samples.Length == 0)
            return null;

        int size = current_raster_size();
        int[] bins = new int[size];
        int max_count = 0;
        double x_minimum = element.XAxis.Scale.Transform(element.XAxis.Minimum);
        double x_span = element.XAxis.Scale.Transform(element.XAxis.Maximum) - x_minimum;
        if (x_span <= 0)
            return null;

        foreach (var sample in samples)
        {
            int[] event_indices = resolve_event_indices(element, sample);
            var x_values = sample.GetChannelValues(element.XAxis.ChannelName, event_indices);
            if (x_values.Length == 0)
                continue;
            for (int index = 0; index < event_indices.Length; index++)
            {
                int bin = to_bin(x_values[index], element.XAxis, x_minimum, x_span, size);
                if (bin < 0)
                    continue;
                max_count = Math.Max(max_count, ++bins[bin]);
            }
        }

        if (max_count == 0)
            return null;

        var pixels = new byte[size * size * 4];
        for (int bin = 0; bin < size; bin++)
        {
            int height = Math.Clamp((int)Math.Round(bins[bin] / (double)max_count * size), 0, size);
            for (int y = size - height; y < size; y++)
                set_pixel(pixels, bin, y, Colors.Black, size);
        }
        return create_bitmap(pixels, size);
    }

    private DensityGrid? create_density_grid(PagePlotElement element)
    {
        var samples = resolve_samples(element).ToArray();
        if (samples.Length == 0)
            return null;

        int size = current_raster_size();
        var density = new int[size, size];
        var color_sums = should_color_dots(element) ? new double[size, size] : null;
        var color_counts = should_color_dots(element) ? new int[size, size] : null;
        int max_density = 0;
        int total_count = 0;
        double x_minimum = element.XAxis.Scale.Transform(element.XAxis.Minimum);
        double x_span = element.XAxis.Scale.Transform(element.XAxis.Maximum) - x_minimum;
        double y_minimum = element.YAxis.Scale.Transform(element.YAxis.Minimum);
        double y_span = element.YAxis.Scale.Transform(element.YAxis.Maximum) - y_minimum;
        if (x_span <= 0 || y_span <= 0)
            return null;

        foreach (var sample in samples)
        {
            int[] event_indices = resolve_event_indices(element, sample);
            var x_values = sample.GetChannelValues(element.XAxis.ChannelName, event_indices);
            var y_values = sample.GetChannelValues(element.YAxis.ChannelName, event_indices);
            var color_values = should_color_dots(element) ? sample.GetChannelValues(element.DotColor.ChannelName, event_indices) : [];
            if (x_values.Length == 0 || y_values.Length == 0)
                continue;

            for (int index = 0; index < event_indices.Length; index++)
            {
                int x_bin = to_bin(x_values[index], element.XAxis, x_minimum, x_span, size);
                int y_bin = to_bin(y_values[index], element.YAxis, y_minimum, y_span, size);
                if (x_bin < 0 || y_bin < 0)
                    continue;
                total_count++;
                max_density = Math.Max(max_density, ++density[x_bin, y_bin]);
                if (color_sums is not null &&
                    color_counts is not null &&
                    index >= 0 &&
                    index < color_values.Length &&
                    !float.IsNaN(color_values[index]) &&
                    !float.IsInfinity(color_values[index]))
                {
                    color_sums[x_bin, y_bin] += transform_dot_color_value(color_values[index], element.DotColor.UseLogScale, element.DotColor.ClampNegativeValuesToZero);
                    color_counts[x_bin, y_bin]++;
                }
            }
        }

        var colors = color_sums is null || color_counts is null
            ? new Color?[size, size]
            : create_dot_colors(element, color_sums, color_counts);
        return max_density == 0 ? null : new DensityGrid(density, colors, max_density, total_count);
    }

    private void draw_axes(DrawingContext context, PagePlotElement element, Rect bounds, Rect plot_rect)
    {
        var spine_pen = new Pen(Brushes.Black, 1);
        var major_pen = new Pen(Brushes.Black, 1);
        var minor_pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotBorder3")), 0.8);
        context.DrawRectangle(null, spine_pen, plot_rect);
        foreach (double value in minor_axis_ticks(element.XAxis))
        {
            double x = data_to_screen(new Point(value, element.YAxis.Minimum), element, plot_rect).X;
            context.DrawLine(minor_pen, new Point(x, plot_rect.Bottom), new Point(x, plot_rect.Bottom + 3));
            context.DrawLine(minor_pen, new Point(x, plot_rect.Top), new Point(x, plot_rect.Top - 3));
        }
        foreach (double value in major_axis_ticks(element.XAxis))
        {
            double x = data_to_screen(new Point(value, element.YAxis.Minimum), element, plot_rect).X;
            context.DrawLine(major_pen, new Point(x, plot_rect.Bottom), new Point(x, plot_rect.Bottom + 5));
            context.DrawLine(major_pen, new Point(x, plot_rect.Top), new Point(x, plot_rect.Top - 5));
            if (element.ShowTickLabels)
                draw_centered_text(context, format_axis_value(value), new Point(x, plot_rect.Bottom + 7), Colors.Black);
        }
        if (!element.IsHistogram)
        {
            foreach (double value in minor_axis_ticks(element.YAxis))
            {
                double y = data_to_screen(new Point(element.XAxis.Minimum, value), element, plot_rect).Y;
                context.DrawLine(minor_pen, new Point(plot_rect.Left - 3, y), new Point(plot_rect.Left, y));
                context.DrawLine(minor_pen, new Point(plot_rect.Right, y), new Point(plot_rect.Right + 3, y));
            }
            foreach (double value in major_axis_ticks(element.YAxis))
            {
                double y = data_to_screen(new Point(element.XAxis.Minimum, value), element, plot_rect).Y;
                context.DrawLine(major_pen, new Point(plot_rect.Left - 5, y), new Point(plot_rect.Left, y));
                context.DrawLine(major_pen, new Point(plot_rect.Right, y), new Point(plot_rect.Right + 5, y));
                if (element.ShowTickLabels)
                    draw_right_aligned_text(context, format_axis_value(value), new Point(plot_rect.Left - 7, y), Colors.Black);
            }
            double y_axis_label_x = bounds.Left + left_axis_label_space / 2;
            draw_vertical_centered_text(context, axis_title(element, element.YAxis), new Point(y_axis_label_x, plot_rect.Top + plot_rect.Height / 2), Colors.Black);
        }
        draw_centered_text_in_band(
            context,
            axis_title(element, element.XAxis),
            new Rect(plot_rect.Left, bounds.Bottom - bottom_axis_label_space, plot_rect.Width, bottom_axis_label_space),
            Colors.Black);
    }

    private static string axis_title(PagePlotElement element, AxisSettings axis)
    {
        string name = axis.ChannelName ?? "";
        if (string.IsNullOrWhiteSpace(name))
            return "";

        var channel = element.Sample?.Channels.FirstOrDefault(item => item.Name == name) ??
                      element.Group?.Channels.FirstOrDefault(item => item.Name == name);
        string label = channel?.Label?.Trim() ?? "";
        return string.IsNullOrWhiteSpace(label) || string.Equals(label, name, StringComparison.Ordinal)
            ? name
            : $"{label} ({name})";
    }

    private void draw_grid(DrawingContext context, PagePlotElement element, Rect plot_rect)
    {
        var pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotText3")), 0.8);
        foreach (double value in major_axis_ticks(element.XAxis))
        {
            double x = data_to_screen(new Point(value, element.YAxis.Minimum), element, plot_rect).X;
            context.DrawLine(pen, new Point(x, plot_rect.Top), new Point(x, plot_rect.Bottom));
        }
        if (element.IsHistogram)
            return;
        foreach (double value in major_axis_ticks(element.YAxis))
        {
            double y = data_to_screen(new Point(element.XAxis.Minimum, value), element, plot_rect).Y;
            context.DrawLine(pen, new Point(plot_rect.Left, y), new Point(plot_rect.Right, y));
        }
    }

    private void draw_gates(DrawingContext context, PagePlotElement element, Rect plot_rect)
    {
        foreach (var gate in resolve_plot_gates(element))
            draw_gate(context, element, gate, plot_rect);
    }

    private void draw_gate(DrawingContext context, PagePlotElement element, GateDefinition gate, Rect plot_rect)
    {
        if (gate.Vertices.Count == 0)
            return;
        var pen = new Pen(Brushes.Black, 1.4);
        if (gate.Kind == GateKind.Rectangle && gate.Vertices.Count >= 2)
        {
            context.DrawRectangle(null, pen, make_rect(data_to_screen(gate.Vertices[0], element, plot_rect), data_to_screen(gate.Vertices[1], element, plot_rect)));
        }
        else if (gate.Kind is GateKind.Threshold or GateKind.Range)
        {
            foreach (var vertex in gate.Vertices)
            {
                double x = data_to_screen(vertex, element, plot_rect).X;
                context.DrawLine(pen, new Point(x, plot_rect.Top), new Point(x, plot_rect.Bottom));
            }
        }
        else if (gate.Kind is GateKind.Quadrant or GateKind.CurlyQuadrant or GateKind.OffsetQuadrant)
        {
            var point = data_to_screen(gate.Vertices[0], element, plot_rect);
            context.DrawLine(pen, new Point(point.X, plot_rect.Top), new Point(point.X, plot_rect.Bottom));
            context.DrawLine(pen, new Point(plot_rect.Left, point.Y), new Point(plot_rect.Right, point.Y));
        }
        else
        {
            for (int index = 0; index < gate.Vertices.Count; index++)
                context.DrawLine(pen, data_to_screen(gate.Vertices[index], element, plot_rect), data_to_screen(gate.Vertices[(index + 1) % gate.Vertices.Count], element, plot_rect));
        }

        if (element.ShowGateAnnotations)
            draw_gate_annotation(context, element, gate, plot_rect);
    }

    private void draw_gate_annotation(DrawingContext context, PagePlotElement element, GateDefinition gate, Rect plot_rect)
    {
        if (gate.Vertices.Count == 0)
            return;

        foreach (var region in annotation_regions(gate))
            draw_gate_region_annotation(context, element, gate, region, plot_rect);
    }

    private void draw_gate_region_annotation(DrawingContext context, PagePlotElement element, GateDefinition gate, PopulationRegion region, Rect plot_rect)
    {
        var outline = new Pen(Brushes.White, gate_label_stroke_width, lineJoin: PenLineJoin.Round);
        foreach (var (_, text, origin) in gate_annotation_lines(element, gate, region, plot_rect))
        {
            if (text.BuildGeometry(origin) is { } geometry)
                context.DrawGeometry(null, outline, geometry);
            context.DrawText(text, origin);
        }
    }

    private const double gate_label_stroke_width = 4;

    private static IEnumerable<(string Content, FormattedText Text, Point Origin)> gate_annotation_lines(
        PagePlotElement element, GateDefinition gate, PopulationRegion region, Rect plot_rect)
    {
        int event_count = 0;
        double parent_frequency = 0;
        int sample_count = 0;
        foreach (var sample in resolve_samples(element))
        {
            var population = find_population(sample.Populations, gate, gate.HasLinkedPopulations ? region : null);
            if (population is null)
                continue;

            event_count += population.EventCount;
            var statistic = population.Statistics.FirstOrDefault(item => item.Kind == StatisticKind.FrequencyOfParent);
            if (statistic is not null)
                parent_frequency += statistic.Value;
            sample_count++;
        }

        if (sample_count > 0)
            parent_frequency /= sample_count;

        string statistics = $"{event_count:N0} ({parent_frequency:0.#}%)";
        string[] lines = element.ShowGateAnnotationNames ? [gate.PopulationName(region), statistics] : [statistics];
        var formatted = lines.Select(line => create_formatted_text(line, Colors.Black)).ToArray();
        double width = formatted.Max(line => line.Width);
        double height = formatted.Sum(line => line.Height);
        var origin = gate_annotation_origin(element, gate, region, plot_rect, width + 6, height + 4);
        if (gate.Kind is GateKind.Polygon or GateKind.Rectangle)
            origin += new Vector(5, 4);

        bool align_right = (gate.Kind is GateKind.Quadrant or GateKind.CurlyQuadrant or GateKind.OffsetQuadrant) &&
            (region is PopulationRegion.TopRight or PopulationRegion.BottomRight);
        double y = origin.Y;
        for (int index = 0; index < lines.Length; index++)
        {
            var text = formatted[index];
            double x = align_right ? origin.X + width - text.Width : origin.X;
            yield return (lines[index], text, new Point(x, y));
            y += text.Height;
        }
    }

    private static Point gate_annotation_origin(PagePlotElement element, GateDefinition gate, PopulationRegion region, Rect plot_rect, double width, double height)
    {
        const double margin = 4;
        if (gate.Kind is GateKind.Polygon or GateKind.Rectangle)
        {
            var top_left = gate_screen_bounds_top_left(element, gate, plot_rect);
            return new Point(
                clamp_to_range(top_left.X, plot_rect.Left + margin, plot_rect.Right - width + 3),
                clamp_to_range(top_left.Y, plot_rect.Top + margin, plot_rect.Bottom - height + 2));
        }

        var anchor = data_to_screen(gate.Vertices[0], element, plot_rect);
        double x = anchor.X + 6;
        double y = anchor.Y;

        if (gate.Kind is GateKind.Quadrant or GateKind.CurlyQuadrant or GateKind.OffsetQuadrant)
        {
            x = region is PopulationRegion.TopRight or PopulationRegion.BottomRight
                ? plot_rect.Right - width - margin + 3
                : plot_rect.Left + margin + 3;
            y = region is PopulationRegion.BottomRight or PopulationRegion.BottomLeft
                ? plot_rect.Bottom - height - margin + 2
                : plot_rect.Top + margin + 2;
        }
        else if (gate.Kind == GateKind.Range)
        {
            x = region switch
            {
                PopulationRegion.BelowRange => plot_rect.Left + margin + 3,
                PopulationRegion.AboveRange => plot_rect.Right - width - margin + 3,
                _ => plot_rect.Left + (plot_rect.Width - width) / 2 + 3
            };
            y = plot_rect.Top + margin + 2;
        }
        else if (gate.Kind == GateKind.Threshold)
        {
            x = region == PopulationRegion.More
                ? plot_rect.Right - width - margin + 3
                : plot_rect.Left + margin + 3;
            y = plot_rect.Top + margin + 2;
        }

        return new Point(
            clamp_to_range(x, plot_rect.Left + margin, plot_rect.Right - width + 3),
            clamp_to_range(y, plot_rect.Top + margin, plot_rect.Bottom - height + 2));
    }

    private static Point gate_screen_bounds_top_left(PagePlotElement element, GateDefinition gate, Rect plot_rect)
    {
        double left = double.PositiveInfinity;
        double top = double.PositiveInfinity;
        foreach (var vertex in gate.Vertices)
        {
            var point = data_to_screen(vertex, element, plot_rect);
            left = Math.Min(left, point.X);
            top = Math.Min(top, point.Y);
        }

        return double.IsFinite(left) && double.IsFinite(top)
            ? new Point(left, top)
            : data_to_screen(gate.Vertices[0], element, plot_rect);
    }

    private static IReadOnlyList<PopulationRegion> annotation_regions(GateDefinition gate) =>
        gate.HasLinkedPopulations ? gate.PopulationRegions : [PopulationRegion.Primary];

    private static double clamp_to_range(double value, double minimum, double maximum) =>
        maximum < minimum ? minimum : Math.Clamp(value, minimum, maximum);

    private static IEnumerable<FlowSample> resolve_samples(PagePlotElement element)
    {
        if (element.Sample is not null)
        {
            yield return element.Sample;
            yield break;
        }
        if (element.Group is not null)
            foreach (var sample in element.Group.Samples)
                yield return sample;
    }

    private static int[] resolve_event_indices(PagePlotElement element, FlowSample sample)
    {
        if (element.Population is not null && ReferenceEquals(element.Sample, sample))
            return element.Population.GetPlotEventIndices();
        if (element.Gate is not null)
        {
            if (!element.UsesPopulation && element.Gate.HasLinkedPopulations)
                return resolve_parent_event_indices(sample, element.Gate);

            var population = find_population(sample.Populations, element.Gate, element.UsesPopulation ? element.PopulationRegion : null);
            if (population is not null)
                return population.GetPlotEventIndices();
        }
        return sample.GetPlotEventIndices();
    }

    private static int[] resolve_parent_event_indices(FlowSample sample, GateDefinition gate)
    {
        if (gate.Parent is null)
            return sample.GetPlotEventIndices();

        var parent = find_population(sample.Populations, gate.Parent, gate.ParentPopulationRegion);
        return parent?.GetPlotEventIndices() ?? sample.GetPlotEventIndices();
    }

    private static IEnumerable<GateDefinition> resolve_plot_gates(PagePlotElement element)
    {
        if (element.Gate is null)
        {
            if (element.Group is null)
                yield break;

            foreach (var gate in element.Group.Gates)
                if (gate_matches_element_axes(gate, element))
                    yield return gate;
            yield break;
        }

        foreach (var child in element.Gate.Children)
        {
            if ((!element.UsesPopulation || child.ParentPopulationRegion == element.PopulationRegion) &&
                gate_matches_element_axes(child, element))
                yield return child;
        }
    }

    private static bool gate_matches_element_axes(GateDefinition gate, PagePlotElement element)
    {
        if (gate.XChannel != element.XAxis.ChannelName)
            return false;
        if (gate.IsOneDimensional || string.IsNullOrWhiteSpace(gate.YChannel))
            return element.IsHistogram;
        return !element.IsHistogram && gate.YChannel == element.YAxis.ChannelName;
    }

    private void drag_over(object? sender, DragEventArgs e)
    {
        e.DragEffects = ResolveDraggedProjectNode(e.DataTransfer) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void drop_node(object? sender, DragEventArgs e)
    {
        if (ResolveDraggedProjectNode(e.DataTransfer) is not { } node)
            return;
        var point = to_page_point(e.GetPosition(this));
        var request = new PageDropRequest(node, point);
        if (AddElementCommand?.CanExecute(request) == true)
            AddElementCommand.Execute(request);
        DraggedProjectNode = null;
        e.Handled = true;
    }

    public static string ProjectNodePayload(ProjectNode node) =>
        ProjectNodePayloadPrefix + node.Key;

    public static ProjectNode? ResolveDraggedProjectNode(IDataTransfer? data)
    {
        if (DraggedProjectNode is not null)
            return DraggedProjectNode;

        string? text = data?.TryGetText();
        if (string.IsNullOrWhiteSpace(text) ||
            !text.StartsWith(ProjectNodePayloadPrefix, StringComparison.Ordinal))
            return null;

        string key = text[ProjectNodePayloadPrefix.Length..];
        return string.IsNullOrWhiteSpace(key) ? null : ResolveProjectNodeByKey?.Invoke(key);
    }

    private void snap_position(PagePlotElement element)
    {
        active_vertical_snap_guide = null;
        active_horizontal_snap_guide = null;
        element.X = Math.Max(0, element.X);
        element.Y = Math.Max(0, element.Y);
        var guides = PageElements.Where(item => !ReferenceEquals(item, element)).ToArray();
        snap_axis(guides.SelectMany(item => new[] { item.X, item.X + item.Width / 2, item.X + item.Width }), element.X, value => { element.X += value - element.X; active_vertical_snap_guide = value; });
        snap_axis(guides.SelectMany(item => new[] { item.Y, item.Y + item.Height / 2, item.Y + item.Height }), element.Y, value => { element.Y += value - element.Y; active_horizontal_snap_guide = value; });
        snap_axis(guides.SelectMany(item => new[] { item.X, item.X + item.Width / 2, item.X + item.Width }), element.X + element.Width / 2, value => { element.X += value - (element.X + element.Width / 2); active_vertical_snap_guide = value; });
        snap_axis(guides.SelectMany(item => new[] { item.Y, item.Y + item.Height / 2, item.Y + item.Height }), element.Y + element.Height / 2, value => { element.Y += value - (element.Y + element.Height / 2); active_horizontal_snap_guide = value; });
        snap_axis(guides.SelectMany(item => new[] { item.X, item.X + item.Width / 2, item.X + item.Width }), element.X + element.Width, value => { element.X += value - (element.X + element.Width); active_vertical_snap_guide = value; });
        snap_axis(guides.SelectMany(item => new[] { item.Y, item.Y + item.Height / 2, item.Y + item.Height }), element.Y + element.Height, value => { element.Y += value - (element.Y + element.Height); active_horizontal_snap_guide = value; });
    }

    private IEnumerable<PagePlotElement> current_selection() =>
        MultipleSelectedElements.Count > 1 ? MultipleSelectedElements : SelectedElement is { } element ? [element] : [];

    private void set_selection(IEnumerable<PagePlotElement> selection)
    {
        var items = selection.ToArray();
        var multiple = items.Length > 1 ? items : [];
        SetCurrentValue(SelectedElementProperty, items.Length == 1 ? items[0] : null);
        if (!MultipleSelectedElements.SequenceEqual(multiple))
            SetCurrentValue(MultipleSelectedElementsProperty, multiple);
    }

    private void begin_group_move(Point pointer)
    {
        drag_start_page = pointer;
        moving_selection = MultipleSelectedElements.Select(element => new SelectionMove(element,
            element.Bounds.TopLeft, (element as PagePolylineElement)?.Vertices.ToArray())).ToArray();
        var bounds = moving_selection.Select(item => item.Element.Bounds).ToArray();
        moving_selection_bounds = new Rect(new Point(bounds.Min(rect => rect.Left), bounds.Min(rect => rect.Top)),
            new Point(bounds.Max(rect => rect.Right), bounds.Max(rect => rect.Bottom)));
    }

    private void update_selection_drag(Point pointer)
    {
        if (marquee_start is { } start)
        {
            var area = make_rect(start, pointer);
            marquee = area;
            var contained = PageElements.Where(element =>
            {
                var bounds = element.Bounds;
                return bounds.Left >= area.Left && bounds.Top >= area.Top &&
                    bounds.Right <= area.Right && bounds.Bottom <= area.Bottom;
            });
            set_selection(marquee_base_selection.Union(contained));
        }
        else if (moving_selection.Length > 0)
        {
            var movement = pointer - drag_start_page;
            if (!has_moved_selection && Math.Abs(movement.X) < 2 && Math.Abs(movement.Y) < 2)
                return;
            has_moved_selection = true;
            var bounds = moving_selection_bounds;
            double x = Math.Max(0, bounds.X + movement.X);
            double y = Math.Max(0, bounds.Y + movement.Y);
            var others = PageElements.Except(moving_selection.Select(item => item.Element)).Select(element => element.Bounds).ToArray();
            x = snap_group_axis(x, bounds.Width, a4_width,
                others.SelectMany(rect => new[] { rect.Left, rect.Center.X, rect.Right }), out active_vertical_snap_guide);
            y = snap_group_axis(y, bounds.Height, a4_height,
                others.SelectMany(rect => new[] { rect.Top, rect.Center.Y, rect.Bottom }), out active_horizontal_snap_guide);
            var offset = new Vector(x - bounds.X, y - bounds.Y);
            foreach (var item in moving_selection)
            {
                if (item.Element is PagePolylineElement polyline && item.Vertices is { Length: > 0 } vertices)
                    polyline.SetVertices(vertices.Select(vertex => vertex + offset));
                else
                {
                    item.Element.X = item.Origin.X + offset.X;
                    item.Element.Y = item.Origin.Y + offset.Y;
                }
            }
        }
        InvalidateVisual();
    }

    private static double snap_group_axis(double start, double length, double grid_spacing, IEnumerable<double> guides,
        out double? snap_guide)
    {
        const double tolerance = 6;
        double best = tolerance + 1;
        double result = start;
        double? guide_position = null;
        double[] edges = [0, length];
        foreach (double edge in edges)
        {
            double grid_line = Math.Round((start + edge) / grid_spacing) * grid_spacing;
            consider(grid_line, edge);
        }
        foreach (double guide in guides)
            foreach (double edge in edges)
                consider(guide, edge);
        snap_guide = guide_position;
        return result;

        void consider(double guide, double edge)
        {
            double candidate = guide - edge;
            double distance = Math.Abs(candidate - start);
            if (candidate < 0 || distance > tolerance || distance >= best)
                return;
            best = distance;
            result = candidate;
            guide_position = guide;
        }
    }

    private double snap_size(PagePlotElement element, double requested)
    {
        active_vertical_snap_guide = null;
        active_horizontal_snap_guide = null;
        double size = Math.Max(Math.Max(element.MinimumWidth, element.MinimumHeight), requested);
        double best_distance = 6.01;
        foreach (var other in PageElements.Where(item => !ReferenceEquals(item, element)))
        {
            foreach (double guide in new[] { other.X, other.X + other.Width })
            {
                double moving_edge = moves_left(resize_corner)
                    ? drag_start_x + drag_start_size - size
                    : drag_start_x + size;
                double distance = Math.Abs(moving_edge - guide);
                if ((moves_left(resize_corner) || moves_right(resize_corner)) && distance < best_distance)
                {
                    double candidate = moves_left(resize_corner)
                        ? drag_start_x + drag_start_size - guide
                        : guide - drag_start_x;
                    if (candidate >= Math.Max(element.MinimumWidth, element.MinimumHeight))
                    {
                        size = candidate;
                        best_distance = distance;
                        active_vertical_snap_guide = guide;
                        active_horizontal_snap_guide = null;
                    }
                }
            }

            foreach (double guide in new[] { other.Y, other.Y + other.Height })
            {
                double moving_edge = moves_top(resize_corner)
                    ? drag_start_y + drag_start_size - size
                    : drag_start_y + size;
                double distance = Math.Abs(moving_edge - guide);
                if ((moves_top(resize_corner) || moves_bottom(resize_corner)) && distance < best_distance)
                {
                    double candidate = moves_top(resize_corner)
                        ? drag_start_y + drag_start_size - guide
                        : guide - drag_start_y;
                    if (candidate >= Math.Max(element.MinimumWidth, element.MinimumHeight))
                    {
                        size = candidate;
                        best_distance = distance;
                        active_horizontal_snap_guide = guide;
                        active_vertical_snap_guide = null;
                    }
                }
            }
        }
        return size;
    }

    private Size snap_rect_size(PagePlotElement element, Size requested)
    {
        active_vertical_snap_guide = null;
        active_horizontal_snap_guide = null;
        double width = Math.Max(element.MinimumWidth, requested.Width);
        double height = Math.Max(element.MinimumHeight, requested.Height);
        foreach (var other in PageElements.Where(item => !ReferenceEquals(item, element)))
        {
            foreach (double guide in new[] { other.X, other.X + other.Width })
            {
                double moving_edge = moves_left(resize_corner)
                    ? drag_start_x + drag_start_width - width
                    : drag_start_x + width;
                if ((moves_left(resize_corner) || moves_right(resize_corner)) && Math.Abs(moving_edge - guide) <= 6)
                {
                    width = moves_left(resize_corner)
                        ? drag_start_x + drag_start_width - guide
                        : guide - drag_start_x;
                    active_vertical_snap_guide = guide;
                }
            }

            foreach (double guide in new[] { other.Y, other.Y + other.Height })
            {
                double moving_edge = moves_top(resize_corner)
                    ? drag_start_y + drag_start_height - height
                    : drag_start_y + height;
                if ((moves_top(resize_corner) || moves_bottom(resize_corner)) && Math.Abs(moving_edge - guide) <= 6)
                {
                    height = moves_top(resize_corner)
                        ? drag_start_y + drag_start_height - guide
                        : guide - drag_start_y;
                    active_horizontal_snap_guide = guide;
                }
            }
        }

        return new Size(Math.Max(element.MinimumWidth, width), Math.Max(element.MinimumHeight, height));
    }

    private Size requested_rect_size(PagePlotElement element, Point point)
    {
        double dx = point.X - drag_start_page.X;
        double dy = point.Y - drag_start_page.Y;
        double width = moves_left(resize_corner)
            ? drag_start_width - dx
            : moves_right(resize_corner) ? drag_start_width + dx : drag_start_width;
        double height = moves_top(resize_corner)
            ? drag_start_height - dy
            : moves_bottom(resize_corner) ? drag_start_height + dy : drag_start_height;
        if (moves_left(resize_corner))
            width = Math.Min(width, drag_start_x + drag_start_width);
        if (moves_top(resize_corner))
            height = Math.Min(height, drag_start_y + drag_start_height);
        return new Size(Math.Max(element.MinimumWidth, width), Math.Max(element.MinimumHeight, height));
    }

    private double requested_square_size(Point point)
    {
        double dx = point.X - drag_start_page.X;
        double dy = point.Y - drag_start_page.Y;
        double width = moves_left(resize_corner)
            ? drag_start_size - dx
            : moves_right(resize_corner) ? drag_start_size + dx : double.NegativeInfinity;
        double height = moves_top(resize_corner)
            ? drag_start_size - dy
            : moves_bottom(resize_corner) ? drag_start_size + dy : double.NegativeInfinity;
        double requested = Math.Max(width, height);
        if (moves_left(resize_corner))
            requested = Math.Min(requested, drag_start_x + drag_start_size);
        if (moves_top(resize_corner))
            requested = Math.Min(requested, drag_start_y + drag_start_size);
        return requested;
    }

    private void apply_resized_rect(PagePlotElement element, Size size)
    {
        if (moves_left(resize_corner))
            element.X = Math.Max(0, drag_start_x + drag_start_width - size.Width);
        if (moves_top(resize_corner))
            element.Y = Math.Max(0, drag_start_y + drag_start_height - size.Height);
    }

    private void apply_resized_square(PagePlotElement element)
    {
        if (moves_left(resize_corner))
            element.X = Math.Max(0, drag_start_x + drag_start_size - element.Size);
        if (moves_top(resize_corner))
            element.Y = Math.Max(0, drag_start_y + drag_start_size - element.Size);
    }

    private static bool moves_left(ResizeCorner handle) =>
        handle is ResizeCorner.TopLeft or ResizeCorner.Left or ResizeCorner.BottomLeft;

    private static bool moves_right(ResizeCorner handle) =>
        handle is ResizeCorner.TopRight or ResizeCorner.Right or ResizeCorner.BottomRight;

    private static bool moves_top(ResizeCorner handle) =>
        handle is ResizeCorner.TopLeft or ResizeCorner.Top or ResizeCorner.TopRight;

    private static bool moves_bottom(ResizeCorner handle) =>
        handle is ResizeCorner.BottomLeft or ResizeCorner.Bottom or ResizeCorner.BottomRight;

    private static bool is_free_aspect_element(PagePlotElement element) =>
        element.ElementKind is PageElementKind.PlatformPlot
            or PageElementKind.StatisticTable
            or PageElementKind.PlatformStatisticTable
            or PageElementKind.PopulationHierarchy
            or PageElementKind.LineAnnotation
            or PageElementKind.TextAnnotation;

    private static bool hit_test_element(PagePlotElement element, Point point)
    {
        if (element is PagePolylineElement polyline)
            return hit_test_polyline(polyline, point);
        if (element is not PageLineElement line)
            return element.Bounds.Contains(point);
        var (start, end) = line_endpoints(line);
        var segment = end - start;
        double length_squared = segment.X * segment.X + segment.Y * segment.Y;
        if (length_squared < 0.01)
            return point_distance(point, start) <= Math.Max(6, line.StrokeWidth + 3);
        var from_start = point - start;
        double t = Math.Clamp((from_start.X * segment.X + from_start.Y * segment.Y) / length_squared, 0, 1);
        var nearest = start + segment * t;
        return point_distance(point, nearest) <= Math.Max(6, line.StrokeWidth + 3);
    }

    private static bool hit_test_polyline(PagePolylineElement polyline, Point point)
    {
        double tolerance = Math.Max(6, polyline.StrokeWidth + 3);
        for (int index = 0; index < polyline.Vertices.Count; index++)
            if (point_distance(point, polyline.Vertices[index]) <= tolerance)
                return true;
        for (int index = 1; index < polyline.Vertices.Count; index++)
            if (point_to_segment_distance(point, polyline.Vertices[index - 1], polyline.Vertices[index]) <= tolerance)
                return true;
        return false;
    }

    private bool try_polyline_vertex_at(Point point, out PagePolylineElement polyline, out int vertex_index)
    {
        foreach (var candidate in PageElements.OfType<PagePolylineElement>().Reverse())
        {
            for (int index = 0; index < candidate.Vertices.Count; index++)
            {
                if (point_distance(point, candidate.Vertices[index]) > Math.Max(7, candidate.StrokeWidth + 4))
                    continue;
                polyline = candidate;
                vertex_index = index;
                return true;
            }
        }
        polyline = null!;
        vertex_index = -1;
        return false;
    }

    private Point snap_polyline_vertex(PagePolylineElement polyline, int vertex_index, Point point)
    {
        active_vertical_snap_guide = null;
        active_horizontal_snap_guide = null;
        double x = Math.Max(0, point.X);
        double y = Math.Max(0, point.Y);
        var other_elements = PageElements.Where(item => !ReferenceEquals(item, polyline));
        var vertical_guides = other_elements.SelectMany(item => new[] { item.X, item.X + item.Width / 2, item.X + item.Width })
            .Concat(polyline.Vertices.Where((_, index) => index != vertex_index).Select(vertex => vertex.X));
        var horizontal_guides = other_elements.SelectMany(item => new[] { item.Y, item.Y + item.Height / 2, item.Y + item.Height })
            .Concat(polyline.Vertices.Where((_, index) => index != vertex_index).Select(vertex => vertex.Y));
        if (nearest_snap_guide(vertical_guides, x) is { } vertical)
        {
            x = vertical;
            active_vertical_snap_guide = vertical;
        }
        if (nearest_snap_guide(horizontal_guides, y) is { } horizontal)
        {
            y = horizontal;
            active_horizontal_snap_guide = horizontal;
        }
        return new Point(x, y);
    }

    private static double? nearest_snap_guide(IEnumerable<double> guides, double value)
    {
        double? result = null;
        double distance = 6.01;
        foreach (double guide in guides)
        {
            double candidate_distance = Math.Abs(value - guide);
            if (candidate_distance > 6 || candidate_distance >= distance)
                continue;
            result = guide;
            distance = candidate_distance;
        }
        return result;
    }

    private static double point_to_segment_distance(Point point, Point start, Point end)
    {
        var segment = end - start;
        double length_squared = segment.X * segment.X + segment.Y * segment.Y;
        if (length_squared < 0.01)
            return point_distance(point, start);
        var from_start = point - start;
        double t = Math.Clamp((from_start.X * segment.X + from_start.Y * segment.Y) / length_squared, 0, 1);
        return point_distance(point, start + segment * t);
    }

    private static double point_distance(Point first, Point second) =>
        Math.Sqrt((first.X - second.X) * (first.X - second.X) + (first.Y - second.Y) * (first.Y - second.Y));

    private void add_polyline_vertex(Point point)
    {
        if (polyline_vertices.Count == 0 || point_distance(polyline_vertices[^1], point) > 0.1)
            polyline_vertices.Add(point);
        annotation_end_page = point;
    }

    private void complete_polyline_annotation()
    {
        drawing_polyline = false;
        if (polyline_vertices.Count >= 2)
        {
            var request = new PageAnnotationRequest(
                PageElementKind.PolylineAnnotation,
                polyline_vertices[0],
                polyline_vertices[^1],
                polyline_vertices.ToArray());
            if (AddElementCommand?.CanExecute(request) == true)
                AddElementCommand.Execute(request);
        }
        polyline_vertices.Clear();
        update_content_extent();
    }

    private static bool is_annotation_tool(PageEditorTool tool) =>
        tool is PageEditorTool.Line or PageEditorTool.Polyline or PageEditorTool.Text;

    private static IEnumerable<PagePlotElement> render_order(IEnumerable<PagePlotElement> elements) =>
        elements.Where(element => element is not PageLineElement)
            .Concat(elements.Where(element => element is PageLineElement));

    private static void snap_axis(IEnumerable<double> guides, double value, Action<double> apply)
    {
        foreach (double guide in guides)
        {
            if (Math.Abs(value - guide) <= 6)
            {
                apply(guide);
                return;
            }
        }
    }

    private Size workspace_size()
    {
        var viewport = viewport_size();
        return new Size(
            Math.Max(Math.Max(viewport.Width, minimum_workspace_width), content_extent.Width),
            Math.Max(Math.Max(viewport.Height, minimum_workspace_height), content_extent.Height));
    }

    private Size viewport_size()
    {
        var bounds = Bounds.Size;
        double width = bounds.Width > 0 ? bounds.Width : ViewportSize.Width;
        double height = bounds.Height > 0 ? bounds.Height : ViewportSize.Height;
        return new Size(Math.Max(1, width), Math.Max(1, height));
    }

    private static Size export_size_for(IReadOnlyList<PagePlotElement> elements)
    {
        if (elements.Count == 0)
            return new Size(workspace_margin, workspace_margin);

        double width = elements.Max(element => element.X + element.Width + workspace_margin);
        double height = elements.Max(element => element.Y + element.Height + workspace_margin);
        return new Size(Math.Ceiling(width), Math.Ceiling(height));
    }

    private static Rect plot_rect_for(Rect bounds, bool show_tick_labels, bool has_y_tick_labels = true)
    {
        double left_margin = left_axis_label_space + (show_tick_labels && has_y_tick_labels ? left_tick_label_space : 0);
        return new Rect(
            bounds.Left + left_margin,
            bounds.Top + title_space,
            Math.Max(40, bounds.Width - left_margin - right_spine_space),
            Math.Max(40, bounds.Height - title_space - bottom_axis_label_space - (show_tick_labels ? bottom_tick_label_space : 0)));
    }

    private static IReadOnlyList<Rect> resize_handle_rects(PagePlotElement element) =>
        [
            resize_handle_rect(element, ResizeCorner.TopLeft),
            resize_handle_rect(element, ResizeCorner.Top),
            resize_handle_rect(element, ResizeCorner.TopRight),
            resize_handle_rect(element, ResizeCorner.Right),
            resize_handle_rect(element, ResizeCorner.BottomRight),
            resize_handle_rect(element, ResizeCorner.Bottom),
            resize_handle_rect(element, ResizeCorner.BottomLeft),
            resize_handle_rect(element, ResizeCorner.Left)
        ];

    private static Rect resize_handle_rect(PagePlotElement element, ResizeCorner corner)
    {
        const double size = 7;
        double x = moves_left(corner)
            ? element.X
            : moves_right(corner) ? element.X + element.Width : element.X + element.Width / 2;
        double y = moves_top(corner)
            ? element.Y
            : moves_bottom(corner) ? element.Y + element.Height : element.Y + element.Height / 2;
        return new Rect(x - size / 2, y - size / 2, size, size);
    }

    private static ResizeCorner resize_corner_at(PagePlotElement element, Point point)
    {
        if (element is PagePolylineElement)
            return ResizeCorner.None;
        foreach (var corner in new[]
                 {
                     ResizeCorner.TopLeft, ResizeCorner.Top, ResizeCorner.TopRight, ResizeCorner.Right,
                     ResizeCorner.BottomRight, ResizeCorner.Bottom, ResizeCorner.BottomLeft, ResizeCorner.Left
                 })
            if (resize_handle_rect(element, corner).Contains(point))
                return corner;
        return ResizeCorner.None;
    }

    private PagePlotElement[] PageElements =>
        Elements is IEnumerable enumerable ? enumerable.OfType<PagePlotElement>().ToArray() : [];

    private void resubscribe_elements()
    {
        if (subscribed_elements is not null)
            subscribed_elements.CollectionChanged -= elements_collection_changed;
        unsubscribe_page_elements();
        subscribed_elements = Elements as INotifyCollectionChanged;
        if (subscribed_elements is not null)
            subscribed_elements.CollectionChanged += elements_collection_changed;
        subscribe_page_elements();
        update_content_extent();
        InvalidateVisual();
    }

    private void elements_collection_changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        unsubscribe_collection_items(e.OldItems);
        subscribe_collection_items(e.NewItems);
        remove_collection_item_caches(e.OldItems);
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            remove_stale_element_caches();
            unsubscribe_page_elements();
            subscribe_page_elements();
        }
        else
        {
            subscribed_page_elements = PageElements;
            resubscribe_platform_population_visibility();
        }
        if (MultipleSelectedElements.Count > 1 && MultipleSelectedElements.Any(element => !PageElements.Contains(element)))
            set_selection(MultipleSelectedElements.Where(PageElements.Contains));
        update_content_extent();
        InvalidateVisual();
    }

    private void remove_collection_item_caches(IList? items)
    {
        if (items is null)
            return;
        foreach (var element in items.OfType<PagePlotElement>())
            remove_element_caches(element.Id);
    }

    private void remove_stale_element_caches()
    {
        var active_ids = PageElements.Select(element => element.Id).ToHashSet();
        foreach (var id in density_grid_cache.Keys.Where(id => !active_ids.Contains(id)).ToArray())
            remove_element_caches(id);
        foreach (var id in element_bitmap_cache.Keys.Where(id => !active_ids.Contains(id)).ToArray())
            remove_element_caches(id);
    }

    private void remove_element_caches(Guid id)
    {
        refreshing_element_ids.Remove(id);
        density_grid_cache.Remove(id);
        contour_geometry_cache.Remove(id);
        plot_bitmap_cache.Remove(id);
        element_bitmap_cache.Remove(id);
    }

    private void clear_render_caches()
    {
        render_cache_refresh_cancellation?.Cancel();
        refreshing_element_ids.Clear();
        density_grid_cache.Clear();
        contour_geometry_cache.Clear();
        plot_bitmap_cache.Clear();
        element_bitmap_cache.Clear();
        InvalidateVisual();
    }

    private void subscribe_page_elements()
    {
        subscribed_page_elements = PageElements;
        subscribe_collection_items(subscribed_page_elements);
        resubscribe_platform_population_visibility();
    }

    private void subscribe_collection_items(IEnumerable? items)
    {
        if (items is null)
            return;
        foreach (var element in items.OfType<PagePlotElement>())
        {
            if (element is PlatformPlotElement plot)
                plot.TryResizeHeatmap(plot.Width, plot.Height);
            element.PropertyChanged += page_element_property_changed;
            element.XAxis.PropertyChanged += page_element_property_changed;
            element.YAxis.PropertyChanged += page_element_property_changed;
            element.DotColor.PropertyChanged += page_element_property_changed;
        }
    }

    private void unsubscribe_page_elements()
    {
        unsubscribe_collection_items(subscribed_page_elements);
        subscribed_page_elements = [];
        resubscribe_platform_population_visibility();
    }

    private void unsubscribe_collection_items(IEnumerable? items)
    {
        if (items is null)
            return;
        foreach (var element in items.OfType<PagePlotElement>())
        {
            element.PropertyChanged -= page_element_property_changed;
            element.XAxis.PropertyChanged -= page_element_property_changed;
            element.YAxis.PropertyChanged -= page_element_property_changed;
            element.DotColor.PropertyChanged -= page_element_property_changed;
        }
    }

    private void resubscribe_platform_population_visibility()
    {
        var active_platforms = subscribed_page_elements
            .OfType<PlatformPlotElement>()
            .Select(element => element.Platform)
            .Where(platform => platform is not null)
            .Cast<Platform>()
            .ToHashSet();
        foreach (var platform in subscribed_plot_platforms.Where(platform => !active_platforms.Contains(platform)).ToArray())
        {
            platform.Populations.CollectionChanged -= platform_populations_changed;
            if (platform is IntensityComparisonPlatform or ClusterPlatform)
                platform.PropertyChanged -= intensity_plot_changed;
            subscribed_plot_platforms.Remove(platform);
        }
        foreach (var platform in active_platforms.Where(platform => subscribed_plot_platforms.Add(platform)))
        {
            platform.Populations.CollectionChanged += platform_populations_changed;
            if (platform is IntensityComparisonPlatform or ClusterPlatform)
                platform.PropertyChanged += intensity_plot_changed;
        }

        var active_populations = active_platforms.SelectMany(platform => platform.Populations).ToHashSet();
        foreach (var population in subscribed_plot_populations.Where(population => !active_populations.Contains(population)).ToArray())
        {
            population.PropertyChanged -= platform_population_visibility_changed;
            subscribed_plot_populations.Remove(population);
        }
        foreach (var population in active_populations.Where(population => subscribed_plot_populations.Add(population)))
            population.PropertyChanged += platform_population_visibility_changed;
    }

    private void platform_populations_changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        resubscribe_platform_population_visibility();
        refresh_platform_plot_elements(platform => ReferenceEquals(platform.Populations, sender));
    }

    private void intensity_plot_changed(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is ClusterPlatform && e.PropertyName == nameof(Platform.HasResults))
            foreach (var element in subscribed_page_elements.OfType<PlatformPlotElement>().Where(item => ReferenceEquals(item.Platform, sender)))
                element.TryResizeHeatmap(element.Width, element.Height);
        if (e.PropertyName is nameof(IntensityComparisonPlatform.DisplayIntensityRange) or nameof(Platform.HasResults)
            or nameof(ClusterPlatform.Palette) or nameof(ClusterPlatform.UseLogScale) or nameof(ClusterPlatform.NormalizeByFeature))
            refresh_platform_plot_elements(platform => ReferenceEquals(platform, sender));
    }

    private void platform_population_visibility_changed(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not PlatformPopulationInput population ||
            e.PropertyName is not (nameof(PlatformPopulationInput.IsSelected) or null or ""))
            return;
        refresh_platform_plot_elements(platform => platform.Populations.Contains(population));
    }

    private void refresh_platform_plot_elements(Func<Platform, bool> predicate)
    {
        foreach (var element in subscribed_page_elements.OfType<PlatformPlotElement>())
        {
            if (element.Platform is not { } platform || !predicate(platform))
                continue;
            remove_element_caches(element.Id);
        }
        InvalidateVisual();
    }

    private void page_element_property_changed(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is PagePlotElement element)
        {
            if (page_property_affects_density_grid(e.PropertyName))
            {
                density_grid_cache.Remove(element.Id);
                contour_geometry_cache.Remove(element.Id);
                plot_bitmap_cache.Remove(element.Id);
            }
            else if (page_property_affects_plot_bitmap(e.PropertyName))
            {
                contour_geometry_cache.Remove(element.Id);
                plot_bitmap_cache.Remove(element.Id);
            }

            if (captured_element is null && moving_selection.Length == 0 &&
                e.PropertyName is (nameof(PagePlotElement.X) or nameof(PagePlotElement.Y) or nameof(PagePlotElement.Size) or nameof(PagePlotElement.Width) or nameof(PagePlotElement.Height)))
                update_content_extent();
            if (e.PropertyName is not (nameof(PagePlotElement.X) or nameof(PagePlotElement.Y)))
                element_bitmap_cache.Remove(element.Id);
        }
        else if (sender is AxisSettings axis)
        {
            foreach (var owner in subscribed_page_elements.Where(item => ReferenceEquals(item.XAxis, axis) || ReferenceEquals(item.YAxis, axis)))
            {
                density_grid_cache.Remove(owner.Id);
                contour_geometry_cache.Remove(owner.Id);
                plot_bitmap_cache.Remove(owner.Id);
                element_bitmap_cache.Remove(owner.Id);
            }
        }
        else if (sender is DotColorSettings dot_color)
        {
            foreach (var owner in subscribed_page_elements.Where(item => ReferenceEquals(item.DotColor, dot_color)))
            {
                density_grid_cache.Remove(owner.Id);
                contour_geometry_cache.Remove(owner.Id);
                plot_bitmap_cache.Remove(owner.Id);
                element_bitmap_cache.Remove(owner.Id);
            }
        }

        InvalidateVisual();
    }

    private static bool page_property_affects_density_grid(string? property_name) =>
        property_name is null
        or nameof(PagePlotElement.PlotMode)
        or nameof(PagePlotElement.DotColor)
        or nameof(PagePlotElement.Sample)
        or nameof(PagePlotElement.Gate)
        or nameof(PagePlotElement.Population);

    private static bool page_property_affects_plot_bitmap(string? property_name) =>
        property_name is nameof(PagePlotElement.PlotMode)
        or nameof(PagePlotElement.ShowOutlierPoints)
        or nameof(PagePlotElement.DrawLargeDots)
        or nameof(PagePlotElement.UsePseudocolor)
        or nameof(PagePlotElement.ShowGateAnnotationNames)
        or nameof(PagePlotElement.ContourLevelCount)
        or nameof(PagePlotElement.DensitySmoothing)
        or nameof(PagePlotElement.DensityPalette);

    private Point to_page_point(Point viewport_point) =>
        new(viewport_point.X + scroll_offset.X, viewport_point.Y + scroll_offset.Y);

    private void set_scroll_offset(Vector requested)
    {
        var viewport = viewport_size();
        var extent = workspace_size();
        scroll_offset = new Vector(
            Math.Clamp(requested.X, 0, Math.Max(0, extent.Width - viewport.Width)),
            Math.Clamp(requested.Y, 0, Math.Max(0, extent.Height - viewport.Height)));
        InvalidateVisual();
    }

    private bool try_begin_scroll_drag(Point point, PointerPressedEventArgs e)
    {
        var bars = scrollbar_geometry();
        if (bars.VerticalThumb.Contains(point))
        {
            scroll_drag_kind = ScrollDragKind.Vertical;
        }
        else if (bars.HorizontalThumb.Contains(point))
        {
            scroll_drag_kind = ScrollDragKind.Horizontal;
        }
        else
        {
            return false;
        }

        drag_start_viewport = point;
        drag_start_scroll_offset = scroll_offset;
        e.Pointer.Capture(this);
        e.Handled = true;
        return true;
    }

    private void update_scroll_drag(Point point)
    {
        var bars = scrollbar_geometry();
        var viewport = viewport_size();
        var extent = workspace_size();
        if (scroll_drag_kind == ScrollDragKind.Vertical)
        {
            double track_span = Math.Max(1, bars.VerticalTrack.Height - bars.VerticalThumb.Height);
            double content_span = Math.Max(0, extent.Height - viewport.Height);
            double delta = (point.Y - drag_start_viewport.Y) / track_span * content_span;
            set_scroll_offset(new Vector(scroll_offset.X, drag_start_scroll_offset.Y + delta));
        }
        else if (scroll_drag_kind == ScrollDragKind.Horizontal)
        {
            double track_span = Math.Max(1, bars.HorizontalTrack.Width - bars.HorizontalThumb.Width);
            double content_span = Math.Max(0, extent.Width - viewport.Width);
            double delta = (point.X - drag_start_viewport.X) / track_span * content_span;
            set_scroll_offset(new Vector(drag_start_scroll_offset.X + delta, scroll_offset.Y));
        }
    }

    private ScrollbarGeometry scrollbar_geometry()
    {
        var viewport = viewport_size();
        var extent = workspace_size();
        bool show_horizontal = extent.Width > viewport.Width + 0.5;
        bool show_vertical = extent.Height > viewport.Height + 0.5;
        double right = viewport.Width - scrollbar_margin;
        double bottom = viewport.Height - scrollbar_margin;
        double horizontal_width = Math.Max(1, viewport.Width - scrollbar_margin * 2 - (show_vertical ? scrollbar_thickness + scrollbar_margin : 0));
        double vertical_height = Math.Max(1, viewport.Height - scrollbar_margin * 2 - (show_horizontal ? scrollbar_thickness + scrollbar_margin : 0));
        var horizontal_track = show_horizontal
            ? new Rect(scrollbar_margin, bottom - scrollbar_thickness, horizontal_width, scrollbar_thickness)
            : default;
        var vertical_track = show_vertical
            ? new Rect(right - scrollbar_thickness, scrollbar_margin, scrollbar_thickness, vertical_height)
            : default;

        var horizontal_thumb = default(Rect);
        if (show_horizontal && horizontal_track.Width > 100)
        {
            double thumb_width = Math.Clamp(horizontal_track.Width * viewport.Width / extent.Width, scrollbar_minimum_thumb, horizontal_track.Width);
            double travel = Math.Max(0, horizontal_track.Width - thumb_width);
            double left = horizontal_track.Left + (extent.Width <= viewport.Width ? 0 : scroll_offset.X / (extent.Width - viewport.Width) * travel);
            horizontal_thumb = new Rect(left, horizontal_track.Top, thumb_width, horizontal_track.Height);
        }

        var vertical_thumb = default(Rect);
        if (show_vertical && vertical_track.Height > 100)
        {
            double thumb_height = Math.Clamp(vertical_track.Height * viewport.Height / extent.Height, scrollbar_minimum_thumb, vertical_track.Height);
            double travel = Math.Max(0, vertical_track.Height - thumb_height);
            double top = vertical_track.Top + (extent.Height <= viewport.Height ? 0 : scroll_offset.Y / (extent.Height - viewport.Height) * travel);
            vertical_thumb = new Rect(vertical_track.Left, top, vertical_track.Width, thumb_height);
        }

        return new ScrollbarGeometry(horizontal_track, horizontal_thumb, vertical_track, vertical_thumb);
    }

    private void draw_manual_scrollbars(DrawingContext context, Rect bounds)
    {
        var bars = scrollbar_geometry();
        var track_brush = new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotOverlayTrack"));
        var thumb_brush = new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotOverlayThemeThumb"));
        if (bars.HorizontalTrack.Width > 0 && bars.HorizontalTrack.Height > 0)
        {
            // context.DrawRectangle(track_brush, null, bars.HorizontalTrack, 4, 4);
            context.DrawRectangle(thumb_brush, null, bars.HorizontalThumb, 5, 5);
        }
        if (bars.VerticalTrack.Width > 0 && bars.VerticalTrack.Height > 0)
        {
            // context.DrawRectangle(track_brush, null, bars.VerticalTrack, 4, 4);
            context.DrawRectangle(thumb_brush, null, bars.VerticalThumb, 5, 5);
        }
    }

    private void draw_a4_grid(DrawingContext context, Size extent)
    {
        var pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotOverlayThemeGuide")), 0.8, DashStyle.Dash);
        var text_brush = new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotOverlayThemeLabelBackground"));
        for (double x = a4_width; x < extent.Width; x += a4_width)
            context.DrawLine(pen, new Point(x, 0), new Point(x, extent.Height));
        for (double y = a4_height; y < extent.Height; y += a4_height)
            context.DrawLine(pen, new Point(0, y), new Point(extent.Width, y));
        var label = new FormattedText("A4", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(TextElement.GetFontFamily(this)), TextElement.GetFontSize(this), text_brush);
        for (double x = 0; x + a4_width <= extent.Width; x += a4_width)
        for (double y = 0; y + a4_height <= extent.Height; y += a4_height)
            context.DrawText(label, new Point(x + 10, y + 8));
    }

    private void update_content_extent()
    {
        var elements = PageElements;
        content_extent = elements.Length == 0
            ? default
            : new Size(
                Math.Ceiling(elements.Max(element => element.X + element.Width + workspace_margin)),
                Math.Ceiling(elements.Max(element => element.Y + element.Height + workspace_margin)));
        update_workspace_size();
    }

    private void update_workspace_size()
    {
        set_scroll_offset(scroll_offset);
        InvalidateVisual();
    }

    private int current_raster_size() =>
        apply_rasterization_resolution
            ? Math.Clamp((int)Math.Round(raster_size * render_scale), raster_size, raster_size * 8)
            : raster_size;

    private static int to_bin(double value, AxisSettings axis, double transformed_minimum, double transformed_span, int size)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return -1;
        double normalized = (axis.Scale.Transform(value) - transformed_minimum) / transformed_span;
        if (double.IsNaN(normalized) || double.IsInfinity(normalized))
            return -1;
        if (normalized < 0 || normalized > 1)
            return -1;
        return Math.Clamp((int)(normalized * (size - 1)), 0, size - 1);
    }

    private static Point data_to_screen(Point data, PagePlotElement element, Rect plot_rect)
    {
        double x = normalize(data.X, element.XAxis);
        double y = normalize(data.Y, element.YAxis);
        return new Point(plot_rect.Left + x * plot_rect.Width, plot_rect.Bottom - y * plot_rect.Height);
    }

    private static double normalize(double value, AxisSettings axis)
    {
        double minimum = axis.Scale.Transform(axis.Minimum);
        double maximum = axis.Scale.Transform(axis.Maximum);
        if (maximum <= minimum)
            return 0;
        return Math.Clamp((axis.Scale.Transform(value) - minimum) / (maximum - minimum), 0, 1);
    }

    private static PopulationResult? find_population(IEnumerable<PopulationResult> populations, GateDefinition gate, PopulationRegion? region = null)
    {
        foreach (var population in populations)
        {
            if (population.Gate == gate && (region is null || population.Region == region))
                return population;
            var child = find_population(population.Children, gate, region);
            if (child is not null)
                return child;
        }
        return null;
    }

    private static double[,] normalized_density_grid(int[,] density, int max_density)
    {
        int size = density.GetLength(0);
        var normalized = new double[size, size];
        double denominator = Math.Log(1 + max_density);
        for (int x = 0; x < size; x++)
        for (int y = 0; y < size; y++)
            if (density[x, y] > 0)
                normalized[x, y] = Math.Log(1 + density[x, y]) / denominator;
        return normalized;
    }

    private static bool should_color_dots(PagePlotElement element) =>
        element.DotColor.HasChannel && element.PlotMode == PlotMode.Dotplot;

    private static Color?[,] create_dot_colors(PagePlotElement element, double[,]? color_sums, int[,]? color_counts)
    {
        if (color_sums is null || color_counts is null)
            return new Color?[raster_size, raster_size];

        int size = color_sums.GetLength(0);
        double minimum = transform_dot_color_value(element.DotColor.RangeMinimum, element.DotColor.UseLogScale, element.DotColor.ClampNegativeValuesToZero);
        double maximum = transform_dot_color_value(element.DotColor.RangeMaximum, element.DotColor.UseLogScale, element.DotColor.ClampNegativeValuesToZero);
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum) || maximum <= minimum)
            return new Color?[size, size];

        var colors = new Color?[size, size];
        for (int x = 0; x < size; x++)
        for (int y = 0; y < size; y++)
        {
            if (color_counts[x, y] <= 0)
                continue;
            double value = color_sums[x, y] / color_counts[x, y];
            double normalized = Math.Clamp((value - minimum) / (maximum - minimum), 0, 1);
            colors[x, y] = PlotColorMaps.ColorAt(element.DotColor.Palette, normalized);
        }

        return colors;
    }

    private static double transform_dot_color_value(double value, bool use_log_scale, bool clamp_negative_values_to_zero = false)
    {
        if (clamp_negative_values_to_zero)
            value = Math.Max(0, value);
        return use_log_scale ? Math.Log10(1 + Math.Max(0, value)) : value;
    }

    private static double[,] smooth_density(double[,] source, int passes)
    {
        passes = Math.Clamp(passes, 0, 12);
        var result = source;
        for (int pass = 0; pass < passes; pass++)
            result = smooth_density_once(result);
        return result;
    }

    private static double[,] smooth_density_once(double[,] source)
    {
        int size = source.GetLength(0);
        double[] kernel = [1, 4, 6, 4, 1];
        var horizontal = new double[size, size];
        var result = new double[size, size];
        for (int x = 0; x < size; x++)
        for (int y = 0; y < size; y++)
        {
            double sum = 0;
            double weight = 0;
            for (int offset = -2; offset <= 2; offset++)
            {
                int sample_x = x + offset;
                if (sample_x < 0 || sample_x >= size)
                    continue;
                sum += source[sample_x, y] * kernel[offset + 2];
                weight += kernel[offset + 2];
            }
            horizontal[x, y] = weight == 0 ? 0 : sum / weight;
        }
        for (int x = 0; x < size; x++)
        for (int y = 0; y < size; y++)
        {
            double sum = 0;
            double weight = 0;
            for (int offset = -2; offset <= 2; offset++)
            {
                int sample_y = y + offset;
                if (sample_y < 0 || sample_y >= size)
                    continue;
                sum += horizontal[x, sample_y] * kernel[offset + 2];
                weight += kernel[offset + 2];
            }
            result[x, y] = weight == 0 ? 0 : sum / weight;
        }
        return result;
    }

    private static void add_dotplot_pixels(byte[] pixels, int[,] density, Color?[,]? colors, int total_count, bool large_dots, int size)
    {
        double threshold = large_dots ? 0 : total_count * 0.00001;
        for (int x = 0; x < size; x++)
        for (int y = 0; y < size; y++)
            if (density[x, y] > threshold)
            {
                var color = colors?[x, y] ?? Colors.Black;
                if (large_dots)
                    set_large_dot(pixels, x, size - 1 - y, color, density[x, y], size);
                else
                    set_pixel(pixels, x, size - 1 - y, color, size);
            }
    }

    private static void add_filled_contour_pixels(byte[] pixels, double[,] normalized_density, double[] levels, int size)
    {
        for (int x = 0; x < size; x++)
        for (int y = 0; y < size; y++)
        {
            double value = normalized_density[x, y];
            int level_index = Array.FindLastIndex(levels, level => value >= level);
            if (level_index < 0)
                continue;

            double normalized_level = (level_index + 1.0) / levels.Length;
            byte shade = Convert.ToByte(250 - normalized_level * 210);
            set_pixel(pixels, x, size - 1 - y, Color.FromRgb(shade, shade, shade), size);
        }
    }

    private static List<Point> contour_cell_points(double bottom_left, double bottom_right, double top_right, double top_left, int x, int y, double level)
    {
        var points = new List<Point>(4);
        add_contour_intersection(points, bottom_left, bottom_right, new Point(x, y), new Point(x + 1, y), level);
        add_contour_intersection(points, bottom_right, top_right, new Point(x + 1, y), new Point(x + 1, y + 1), level);
        add_contour_intersection(points, top_right, top_left, new Point(x + 1, y + 1), new Point(x, y + 1), level);
        add_contour_intersection(points, top_left, bottom_left, new Point(x, y + 1), new Point(x, y), level);
        if (points.Count == 4)
            return [points[0], points[1], points[2], points[3]];
        return points;
    }

    private static void add_contour_intersection(List<Point> points, double first_value, double second_value, Point first, Point second, double level)
    {
        if ((first_value < level && second_value < level) || (first_value > level && second_value > level) || Math.Abs(first_value - second_value) < double.Epsilon)
            return;

        double t = Math.Clamp((level - first_value) / (second_value - first_value), 0, 1);
        points.Add(new Point(first.X + (second.X - first.X) * t, first.Y + (second.Y - first.Y) * t));
    }

    private static double[] contour_levels(int count)
    {
        count = Math.Clamp(count, 2, 80);
        var levels = new double[count];
        for (int index = 0; index < count; index++)
            levels[index] = 0.08 + 0.88 * (index + 1) / (count + 1);
        return levels;
    }

    private static Color plot_color(double value, PagePlotElement element)
    {
        value = Math.Clamp(value, 0, 1);
        if (element.PlotMode == PlotMode.Zebra)
        {
            Color[] cycle =
            [
                gated.Shared.ThemeResources.AppColor("PlotText3"),
                gated.Shared.ThemeResources.AppColor("PlotText5"),
                gated.Shared.ThemeResources.AppColor("PlotBorder3"),
                gated.Shared.ThemeResources.AppColor("PlotBackground4"),
                Colors.Black
            ];
            int bands = Math.Clamp(element.ContourLevelCount * 5, 10, 400);
            int band = Math.Clamp((int)Math.Floor(value * bands), 0, bands - 1);
            return cycle[band % cycle.Length];
        }

        if (!element.UsePseudocolor)
        {
            byte shade = Convert.ToByte(255 - value * 220);
            return Color.FromRgb(shade, shade, shade);
        }

        return PlotColorMaps.ColorAt(element.DensityPalette, value);
    }

    private static byte to_byte(double value) =>
        Convert.ToByte(Math.Clamp((int)Math.Round(value), 0, 255));

    private static WriteableBitmap create_bitmap(byte[] pixels, int size)
    {
        var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var frame = bitmap.Lock();
        int row_bytes = size * 4;
        if (frame.RowBytes == row_bytes)
        {
            Marshal.Copy(pixels, 0, frame.Address, pixels.Length);
            return bitmap;
        }
        for (int y = 0; y < size; y++)
            Marshal.Copy(pixels, y * row_bytes, IntPtr.Add(frame.Address, y * frame.RowBytes), row_bytes);
        return bitmap;
    }

    private static void set_pixel(byte[] pixels, int x, int y, Color color, int size)
    {
        if (x < 0 || x >= size || y < 0 || y >= size)
            return;

        int offset = (y * size + x) * 4;
        pixels[offset] = premultiply(color.B, color.A);
        pixels[offset + 1] = premultiply(color.G, color.A);
        pixels[offset + 2] = premultiply(color.R, color.A);
        pixels[offset + 3] = color.A;
    }

    private static void set_large_dot(byte[] pixels, int center_x, int center_y, Color color, int count, int size)
    {
        if (count <= 0)
            return;

        byte alpha = to_alpha(color.A * (1 - Math.Pow(1 - large_dot_opacity, count)));
        double scaled_radius = large_dot_radius * size / raster_size;
        int radius = (int)Math.Ceiling(scaled_radius);
        for (int y = center_y - radius; y <= center_y + radius; y++)
        for (int x = center_x - radius; x <= center_x + radius; x++)
        {
            double distance = Math.Sqrt((x - center_x) * (x - center_x) + (y - center_y) * (y - center_y));
            if (distance > scaled_radius)
                continue;

            blend_pixel(pixels, x, y, Color.FromArgb(alpha, color.R, color.G, color.B), size);
        }
    }

    private static void blend_pixel(byte[] pixels, int x, int y, Color color, int size)
    {
        if (x < 0 || x >= size || y < 0 || y >= size)
            return;

        int offset = (y * size + x) * 4;
        byte source_alpha = color.A;
        double inverse_alpha = 1 - source_alpha / 255.0;
        pixels[offset] = to_alpha(premultiply(color.B, source_alpha) + pixels[offset] * inverse_alpha);
        pixels[offset + 1] = to_alpha(premultiply(color.G, source_alpha) + pixels[offset + 1] * inverse_alpha);
        pixels[offset + 2] = to_alpha(premultiply(color.R, source_alpha) + pixels[offset + 2] * inverse_alpha);
        pixels[offset + 3] = to_alpha(source_alpha + pixels[offset + 3] * inverse_alpha);
    }

    private static byte premultiply(byte channel, byte alpha) =>
        Convert.ToByte(channel * alpha / 255);

    private static byte to_alpha(double value) =>
        Convert.ToByte(Math.Clamp((int)Math.Round(value), 0, 255));

    private static IEnumerable<double> major_axis_ticks(AxisSettings axis)
    {
        return Configuration.MajorAxisTicks(axis).Where(value => value >= axis.Minimum && value <= axis.Maximum);
    }

    private static IEnumerable<double> minor_axis_ticks(AxisSettings axis)
    {
        if (axis.Maximum <= axis.Minimum)
            yield break;

        foreach (double value in Configuration.MinorAxisTicks(axis))
            if (value >= axis.Minimum && value <= axis.Maximum)
                yield return value;
    }

    private void draw_snap_guides(DrawingContext context, Rect bounds)
    {
        if (active_vertical_snap_guide is null && active_horizontal_snap_guide is null)
            return;

        var pen = new Pen(new SolidColorBrush(gated.Shared.ThemeResources.AppColor("PlotTheme4")), 0.8, DashStyle.Dash);
        if (active_vertical_snap_guide is { } x)
            context.DrawLine(pen, new Point(x, bounds.Top), new Point(x, bounds.Bottom));
        if (active_horizontal_snap_guide is { } y)
            context.DrawLine(pen, new Point(bounds.Left, y), new Point(bounds.Right, y));
    }

    private static string format_axis_value(double value) =>
        Configuration.FormatAxisValue(value);

    private static Rect make_rect(Point first, Point second) =>
        new(Math.Min(first.X, second.X), Math.Min(first.Y, second.Y), Math.Abs(first.X - second.X), Math.Abs(first.Y - second.Y));

    private void draw_centered_text(DrawingContext context, string text, Point origin, Color color)
    {
        var formatted = create_formatted_text(text, color);
        context.DrawText(formatted, new Point(origin.X - formatted.Width / 2, origin.Y));
    }

    private void draw_centered_text_in_band(DrawingContext context, string text, Rect band, Color color, bool bolded = false)
    {
        var formatted = create_formatted_text(text, color, bolded);
        context.DrawText(
            formatted,
            new Point(
                band.Left + (band.Width - formatted.Width) / 2,
                band.Top + (band.Height - formatted.Height) / 2));
    }

    private void draw_right_aligned_text(DrawingContext context, string text, Point origin, Color color)
    {
        var formatted = create_formatted_text(text, color);
        context.DrawText(formatted, new Point(origin.X - formatted.Width, origin.Y - formatted.Height / 2));
    }

    private void draw_vertical_centered_text(DrawingContext context, string text, Point center, Color color,
        bool draw_glyph_geometry = false)
    {
        var formatted = create_formatted_text(text, color);
        var transform = Matrix.CreateRotation(-Math.PI / 2) * Matrix.CreateTranslation(center.X, center.Y);
        var origin = new Point(-formatted.Width / 2, -formatted.Height / 2);
        using (context.PushTransform(transform))
        {
            if (draw_glyph_geometry && formatted.BuildGeometry(origin) is { } glyphs)
                context.DrawGeometry(new SolidColorBrush(color), null, glyphs);
            else
                context.DrawText(formatted, origin);
        }
    }

    private static FormattedText create_formatted_text(string text, Color color, bool bolded = false) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, layout_typeface(bolded), layout_font_size, new SolidColorBrush(color));

    private static Typeface layout_typeface(bool bolded = false) =>
        new(annotation_font_family(Configuration.Preferences.LayoutFontFamily), FontStyle.Normal,
            bolded ? FontWeight.Bold : FontWeight.Normal);

    private static string escape_xml(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static void append_svg_gates(StringBuilder svg, PagePlotElement element)
    {
        Rect plot = plot_rect_for(new Rect(0, 0, element.Size, element.Size), element.ShowTickLabels);
        foreach (var gate in resolve_plot_gates(element))
        {
            if (gate.Vertices.Count == 0)
                continue;
            if (gate.Kind == GateKind.Rectangle && gate.Vertices.Count >= 2)
            {
                var rect = make_rect(data_to_screen(gate.Vertices[0], element, plot), data_to_screen(gate.Vertices[1], element, plot));
                svg.AppendLine($"""<rect x="{rect.X.ToString(CultureInfo.InvariantCulture)}" y="{rect.Y.ToString(CultureInfo.InvariantCulture)}" width="{rect.Width.ToString(CultureInfo.InvariantCulture)}" height="{rect.Height.ToString(CultureInfo.InvariantCulture)}" fill="none" stroke="black" stroke-width="1.4"/>""");
            }
            else if (gate.Kind is GateKind.Threshold or GateKind.Range)
            {
                foreach (var vertex in gate.Vertices)
                {
                    double x = data_to_screen(vertex, element, plot).X;
                    svg.AppendLine($"""<line x1="{x.ToString(CultureInfo.InvariantCulture)}" y1="{plot.Top.ToString(CultureInfo.InvariantCulture)}" x2="{x.ToString(CultureInfo.InvariantCulture)}" y2="{plot.Bottom.ToString(CultureInfo.InvariantCulture)}" stroke="black" stroke-width="1.4"/>""");
                }
            }
            else if (gate.Kind is GateKind.Quadrant or GateKind.CurlyQuadrant or GateKind.OffsetQuadrant)
            {
                var point = data_to_screen(gate.Vertices[0], element, plot);
                svg.AppendLine($"""<line x1="{point.X.ToString(CultureInfo.InvariantCulture)}" y1="{plot.Top.ToString(CultureInfo.InvariantCulture)}" x2="{point.X.ToString(CultureInfo.InvariantCulture)}" y2="{plot.Bottom.ToString(CultureInfo.InvariantCulture)}" stroke="black" stroke-width="1.4"/>""");
                svg.AppendLine($"""<line x1="{plot.Left.ToString(CultureInfo.InvariantCulture)}" y1="{point.Y.ToString(CultureInfo.InvariantCulture)}" x2="{plot.Right.ToString(CultureInfo.InvariantCulture)}" y2="{point.Y.ToString(CultureInfo.InvariantCulture)}" stroke="black" stroke-width="1.4"/>""");
            }
            else
            {
                var points = string.Join(" ", gate.Vertices.Select(vertex =>
                {
                    var point = data_to_screen(vertex, element, plot);
                    return $"{point.X.ToString(CultureInfo.InvariantCulture)},{point.Y.ToString(CultureInfo.InvariantCulture)}";
                }));
                svg.AppendLine($"""<polygon points="{points}" fill="none" stroke="black" stroke-width="1.4"/>""");
            }

            if (element.ShowGateAnnotations)
                append_svg_gate_annotation(svg, element, gate, plot);
        }
    }

    private static void append_svg_axes(StringBuilder svg, PagePlotElement element)
    {
        Rect plot = plot_rect_for(new Rect(0, 0, element.Size, element.Size), element.ShowTickLabels);
        svg.AppendLine($"""<rect x="{plot.Left.ToString(CultureInfo.InvariantCulture)}" y="{plot.Top.ToString(CultureInfo.InvariantCulture)}" width="{plot.Width.ToString(CultureInfo.InvariantCulture)}" height="{plot.Height.ToString(CultureInfo.InvariantCulture)}" fill="none" stroke="black" stroke-width="1"/>""");
        foreach (double value in minor_axis_ticks(element.XAxis))
        {
            double x = data_to_screen(new Point(value, element.YAxis.Minimum), element, plot).X;
            svg.AppendLine($"""<line x1="{x.ToString(CultureInfo.InvariantCulture)}" y1="{plot.Bottom.ToString(CultureInfo.InvariantCulture)}" x2="{x.ToString(CultureInfo.InvariantCulture)}" y2="{(plot.Bottom + 3).ToString(CultureInfo.InvariantCulture)}" stroke="#5a5a5a" stroke-width="0.8"/>""");
            svg.AppendLine($"""<line x1="{x.ToString(CultureInfo.InvariantCulture)}" y1="{plot.Top.ToString(CultureInfo.InvariantCulture)}" x2="{x.ToString(CultureInfo.InvariantCulture)}" y2="{(plot.Top - 3).ToString(CultureInfo.InvariantCulture)}" stroke="#5a5a5a" stroke-width="0.8"/>""");
        }
        foreach (double value in major_axis_ticks(element.XAxis))
        {
            double x = data_to_screen(new Point(value, element.YAxis.Minimum), element, plot).X;
            svg.AppendLine($"""<line x1="{x.ToString(CultureInfo.InvariantCulture)}" y1="{plot.Bottom.ToString(CultureInfo.InvariantCulture)}" x2="{x.ToString(CultureInfo.InvariantCulture)}" y2="{(plot.Bottom + 5).ToString(CultureInfo.InvariantCulture)}" stroke="black" stroke-width="1"/>""");
            svg.AppendLine($"""<line x1="{x.ToString(CultureInfo.InvariantCulture)}" y1="{plot.Top.ToString(CultureInfo.InvariantCulture)}" x2="{x.ToString(CultureInfo.InvariantCulture)}" y2="{(plot.Top - 5).ToString(CultureInfo.InvariantCulture)}" stroke="black" stroke-width="1"/>""");
            if (element.ShowTickLabels)
                svg.AppendLine($"""<text x="{x.ToString(CultureInfo.InvariantCulture)}" y="{(plot.Bottom + 16).ToString(CultureInfo.InvariantCulture)}" text-anchor="middle" fill="black">{escape_xml(format_axis_value(value))}</text>""");
        }
        if (!element.IsHistogram)
        {
            foreach (double value in minor_axis_ticks(element.YAxis))
            {
                double y = data_to_screen(new Point(element.XAxis.Minimum, value), element, plot).Y;
                svg.AppendLine($"""<line x1="{(plot.Left - 3).ToString(CultureInfo.InvariantCulture)}" y1="{y.ToString(CultureInfo.InvariantCulture)}" x2="{plot.Left.ToString(CultureInfo.InvariantCulture)}" y2="{y.ToString(CultureInfo.InvariantCulture)}" stroke="#5a5a5a" stroke-width="0.8"/>""");
                svg.AppendLine($"""<line x1="{plot.Right.ToString(CultureInfo.InvariantCulture)}" y1="{y.ToString(CultureInfo.InvariantCulture)}" x2="{(plot.Right + 3).ToString(CultureInfo.InvariantCulture)}" y2="{y.ToString(CultureInfo.InvariantCulture)}" stroke="#5a5a5a" stroke-width="0.8"/>""");
            }
            foreach (double value in major_axis_ticks(element.YAxis))
            {
                double y = data_to_screen(new Point(element.XAxis.Minimum, value), element, plot).Y;
                svg.AppendLine($"""<line x1="{(plot.Left - 5).ToString(CultureInfo.InvariantCulture)}" y1="{y.ToString(CultureInfo.InvariantCulture)}" x2="{plot.Left.ToString(CultureInfo.InvariantCulture)}" y2="{y.ToString(CultureInfo.InvariantCulture)}" stroke="black" stroke-width="1"/>""");
                svg.AppendLine($"""<line x1="{plot.Right.ToString(CultureInfo.InvariantCulture)}" y1="{y.ToString(CultureInfo.InvariantCulture)}" x2="{(plot.Right + 5).ToString(CultureInfo.InvariantCulture)}" y2="{y.ToString(CultureInfo.InvariantCulture)}" stroke="black" stroke-width="1"/>""");
                if (element.ShowTickLabels)
                    svg.AppendLine($"""<text x="{(plot.Left - 7).ToString(CultureInfo.InvariantCulture)}" y="{(y + 3).ToString(CultureInfo.InvariantCulture)}" text-anchor="end" fill="black">{escape_xml(format_axis_value(value))}</text>""");
            }
        }
        double x_axis_label_y = element.Size - bottom_axis_label_space / 2 + 4;
        double y_axis_label_x = left_axis_label_space / 2;
        svg.AppendLine($"""<text x="{(plot.Left + plot.Width / 2).ToString(CultureInfo.InvariantCulture)}" y="{x_axis_label_y.ToString(CultureInfo.InvariantCulture)}" text-anchor="middle" fill="black">{escape_xml(axis_title(element, element.XAxis))}</text>""");
        if (!element.IsHistogram)
            svg.AppendLine($"""<text x="{y_axis_label_x.ToString(CultureInfo.InvariantCulture)}" y="{(plot.Top + plot.Height / 2).ToString(CultureInfo.InvariantCulture)}" transform="rotate(-90 {y_axis_label_x.ToString(CultureInfo.InvariantCulture)} {(plot.Top + plot.Height / 2).ToString(CultureInfo.InvariantCulture)})" text-anchor="middle" fill="black">{escape_xml(axis_title(element, element.YAxis))}</text>""");
    }

    private void append_svg_contours(StringBuilder svg, PagePlotElement element)
    {
        var geometry = get_contour_geometry(element);
        if (geometry is null)
            return;

        Rect plot = plot_rect_for(new Rect(0, 0, element.Size, element.Size), element.ShowTickLabels);
        foreach (var segment in geometry.Segments)
        {
            var start = density_to_screen(segment.Start, plot, geometry.Size);
            var end = density_to_screen(segment.End, plot, geometry.Size);
            svg.AppendLine($"""<line x1="{start.X.ToString(CultureInfo.InvariantCulture)}" y1="{start.Y.ToString(CultureInfo.InvariantCulture)}" x2="{end.X.ToString(CultureInfo.InvariantCulture)}" y2="{end.Y.ToString(CultureInfo.InvariantCulture)}" stroke="black" stroke-width="1.1" fill="none"/>""");
        }
    }

    private static void append_svg_gate_annotation(StringBuilder svg, PagePlotElement element, GateDefinition gate, Rect plot)
    {
        if (gate.Vertices.Count == 0)
            return;

        foreach (var region in annotation_regions(gate))
            append_svg_gate_region_annotation(svg, element, gate, region, plot);
    }

    private static void append_svg_gate_region_annotation(StringBuilder svg, PagePlotElement element, GateDefinition gate, PopulationRegion region, Rect plot)
    {
        using var typeface = SkiaSharp.SKTypeface.FromFamilyName(Configuration.Preferences.LayoutFontFamily);
        using var font = new SkiaSharp.SKFont(typeface, (float)layout_font_size);
        foreach (var (content, text, origin) in gate_annotation_lines(element, gate, region, plot))
        {
            double baseline = origin.Y + text.Baseline;
            string position = $"""x="{svg_number(origin.X)}" y="{svg_number(baseline)}" """;
            string label = escape_xml(content);
            using var path = font.GetTextPath(content, new SkiaSharp.SKPoint((float)origin.X, (float)baseline));
            if (!path.IsEmpty)
                svg.AppendLine($"""<path d="{path.ToSvgPathData()}" fill="none" stroke="white" stroke-width="{svg_number(gate_label_stroke_width)}" stroke-linejoin="round" pointer-events="none" aria-hidden="true"/>""");
            svg.AppendLine($"""<text {position} fill="black">{label}</text>""");
        }
    }

    private void append_svg_platform_plot(StringBuilder svg, PlatformPlotElement element)
    {
        if (element.Platform is IntensityComparisonPlatform or ClusterPlatform)
        {
            append_svg_element_bitmap(svg, element);
            return;
        }
        var bounds = new Rect(0, 0, element.Width, element.Height);
        append_svg_centered_text(svg, element.Title, new Rect(0, 0, element.Width, title_space), Colors.Black, bolded: true);
        var plot_rect = plot_rect_for(bounds, element.ShowTickLabels);
        var presentation = element.Platform is null
            ? PlatformPresentation.Empty
            : PlatformCatalog.Get(element.Platform.Kind).CreatePresentation(element.Platform);
        var document = !string.IsNullOrWhiteSpace(element.OutputKey)
            ? presentation.Plot(element.OutputKey)
            : presentation.Plots.FirstOrDefault();
        if (document is null || !document.Series.Any(item => item.X.Length > 0 && item.Y.Length > 0))
        {
            append_svg_centered_text(svg, "No platform plot data", plot_rect, Colors.Gray);
            return;
        }

        var points = document.Series
            .SelectMany(item => item.X.Zip(item.Y).Where(pair => double.IsFinite(pair.First) && double.IsFinite(pair.Second)))
            .ToArray();
        double transformed_min_x = document.XScale.Transform(document.Minimum);
        double transformed_max_x = document.XScale.Transform(document.Maximum);
        if (points.Length == 0 ||
            !double.IsFinite(transformed_min_x) ||
            !double.IsFinite(transformed_max_x) ||
            transformed_max_x <= transformed_min_x)
        {
            append_svg_centered_text(svg, "No platform plot data", plot_rect, Colors.Gray);
            return;
        }

        double min_y = Math.Min(0, points.Min(item => item.Second));
        double max_y = points.Max(item => item.Second);
        if (max_y <= min_y)
            max_y = min_y + 1;
        max_y *= 1.08;

        append_svg_platform_axes_and_grid(
            svg,
            element,
            document,
            bounds,
            plot_rect,
            transformed_min_x,
            transformed_max_x,
            min_y,
            max_y);

        string clip_id = $"platform-plot-{element.Id:N}";
        svg.AppendLine($"<defs><clipPath id=\"{clip_id}\"><rect x=\"{svg_number(plot_rect.X)}\" y=\"{svg_number(plot_rect.Y)}\" width=\"{svg_number(plot_rect.Width)}\" height=\"{svg_number(plot_rect.Height)}\"/></clipPath></defs>");
        svg.AppendLine($"<g clip-path=\"url(#{clip_id})\">");
        foreach (var series in document.Series)
        {
            int count = Math.Min(series.X.Length, series.Y.Length);
            var curve_points = new List<Point>(count);
            for (int index = 0; index < count; index++)
            {
                if (!double.IsFinite(series.X[index]) || !double.IsFinite(series.Y[index]))
                    continue;
                double transformed_x = document.XScale.Transform(series.X[index]);
                if (!double.IsFinite(transformed_x))
                    continue;
                double x = plot_rect.Left + (transformed_x - transformed_min_x) / (transformed_max_x - transformed_min_x) * plot_rect.Width;
                double y = plot_rect.Bottom - (Math.Max(0, series.Y[index]) - min_y) / (max_y - min_y) * plot_rect.Height;
                curve_points.Add(new Point(x, y));
            }
            if (curve_points.Count < 2)
                continue;

            Color color = platform_plot_color(series);
            string point_text = string.Join(" ", curve_points.Select(point => $"{svg_number(point.X)},{svg_number(point.Y)}"));
            if (series.Role == PlatformSeriesRole.Component && element.Platform is not null && platform_fill_components(element.Platform))
            {
                string path_points = string.Join(" ", curve_points.Select(point => $"{svg_number(point.X)} {svg_number(point.Y)}"));
                string path = $"M {svg_number(curve_points[0].X)} {svg_number(plot_rect.Bottom)} L {path_points} L {svg_number(curve_points[^1].X)} {svg_number(plot_rect.Bottom)} Z";
                svg.AppendLine($"<path d=\"{path}\" fill=\"{svg_color(color)}\" fill-opacity=\"0.118\" stroke=\"none\"/>");
            }

            double stroke_width = series.Role == PlatformSeriesRole.Observed ? 2.4 : 1.1;
            svg.AppendLine($"<polyline points=\"{point_text}\" fill=\"none\" stroke=\"{svg_color(color)}\" stroke-opacity=\"{svg_opacity(color)}\" stroke-width=\"{svg_number(stroke_width)}\" stroke-linejoin=\"round\" stroke-linecap=\"round\"/>");
        }
        svg.AppendLine("</g>");
    }

    private static void append_svg_platform_axes_and_grid(
        StringBuilder svg,
        PlatformPlotElement element,
        PlatformPlotDocument document,
        Rect bounds,
        Rect plot_rect,
        double transformed_min_x,
        double transformed_max_x,
        double min_y,
        double max_y)
    {
        string minor_color = svg_color(gated.Shared.ThemeResources.AppColor("PlotBorder3"));
        string major_grid_color = svg_color(gated.Shared.ThemeResources.AppColor("PlotText3"));
        string minor_grid_color = svg_color(gated.Shared.ThemeResources.AppColor("PlotText1"));
        var minor_y_ticks = platform_y_ticks(min_y, max_y, major: false).ToArray();
        var major_y_ticks = platform_y_ticks(min_y, max_y, major: true).ToArray();
        double y_tick_interval = tick_interval(major_y_ticks, max_y - min_y);

        foreach (double tick in minor_y_ticks)
        {
            double y = plot_rect.Bottom - (tick - min_y) / (max_y - min_y) * plot_rect.Height;
            if (element.ShowGridlines)
                append_svg_line(svg, plot_rect.Left, y, plot_rect.Right, y, minor_grid_color, 0.6);
            append_svg_line(svg, plot_rect.Left - 3, y, plot_rect.Left, y, minor_color, 0.8);
            append_svg_line(svg, plot_rect.Right, y, plot_rect.Right + 3, y, minor_color, 0.8);
        }
        foreach (double tick in major_y_ticks)
        {
            double y = plot_rect.Bottom - (tick - min_y) / (max_y - min_y) * plot_rect.Height;
            if (element.ShowGridlines)
                append_svg_line(svg, plot_rect.Left, y, plot_rect.Right, y, major_grid_color, 0.8);
            append_svg_line(svg, plot_rect.Left - 5, y, plot_rect.Left, y, "black", 1);
            append_svg_line(svg, plot_rect.Right, y, plot_rect.Right + 5, y, "black", 1);
            if (element.ShowTickLabels)
                svg.AppendLine($"<text x=\"{svg_number(plot_rect.Left - 7)}\" y=\"{svg_number(y + 3)}\" text-anchor=\"end\" fill=\"black\">{escape_xml(Configuration.FormatAxisValue(tick, y_tick_interval))}</text>");
        }

        foreach (var tick in platform_x_ticks(document, major: false))
        {
            double x = plot_rect.Left + (tick.Position - transformed_min_x) / (transformed_max_x - transformed_min_x) * plot_rect.Width;
            if (element.ShowGridlines)
                append_svg_line(svg, x, plot_rect.Top, x, plot_rect.Bottom, minor_grid_color, 0.6);
            append_svg_line(svg, x, plot_rect.Bottom, x, plot_rect.Bottom + 3, minor_color, 0.8);
            append_svg_line(svg, x, plot_rect.Top, x, plot_rect.Top - 3, minor_color, 0.8);
        }
        foreach (var tick in platform_x_ticks(document, major: true))
        {
            double x = plot_rect.Left + (tick.Position - transformed_min_x) / (transformed_max_x - transformed_min_x) * plot_rect.Width;
            if (element.ShowGridlines)
                append_svg_line(svg, x, plot_rect.Top, x, plot_rect.Bottom, major_grid_color, 0.8);
            append_svg_line(svg, x, plot_rect.Bottom, x, plot_rect.Bottom + 5, "black", 1);
            append_svg_line(svg, x, plot_rect.Top, x, plot_rect.Top - 5, "black", 1);
            if (element.ShowTickLabels)
                svg.AppendLine($"<text x=\"{svg_number(x)}\" y=\"{svg_number(plot_rect.Bottom + 16)}\" text-anchor=\"middle\" fill=\"black\">{escape_xml(tick.Label)}</text>");
        }

        svg.AppendLine($"<rect x=\"{svg_number(plot_rect.X)}\" y=\"{svg_number(plot_rect.Y)}\" width=\"{svg_number(plot_rect.Width)}\" height=\"{svg_number(plot_rect.Height)}\" fill=\"none\" stroke=\"black\" stroke-width=\"1\"/>");
        svg.AppendLine($"<text x=\"{svg_number(plot_rect.Center.X)}\" y=\"{svg_number(bounds.Bottom - bottom_axis_label_space / 2 + 4)}\" text-anchor=\"middle\" fill=\"black\">{escape_xml(document.XLabel)}</text>");
        double y_label_x = bounds.Left + left_axis_label_space / 2;
        double y_label_y = plot_rect.Center.Y;
        svg.AppendLine($"<text x=\"{svg_number(y_label_x)}\" y=\"{svg_number(y_label_y)}\" transform=\"rotate(-90 {svg_number(y_label_x)} {svg_number(y_label_y)})\" text-anchor=\"middle\" dominant-baseline=\"central\" fill=\"black\">{escape_xml(document.YLabel)}</text>");
    }

    private void append_svg_platform_statistic_table(StringBuilder svg, PlatformStatisticTableElement element)
    {
        var bounds = new Rect(0, 0, element.Width, element.Height);
        var (columns, rows, colors) = platform_statistic_table_data(element.Platform, element.OutputKey);
        var table = table_rect_for(bounds);
        var defaults = table_column_widths(columns, rows, table.Width);
        var visible_layouts = element.EnsureColumnLayouts(columns, defaults)
            .Where(layout => layout.IsVisible && layout.SourceIndex >= 0 && layout.SourceIndex < columns.Length)
            .OrderBy(layout => layout.SourceIndex)
            .ToArray();
        if (visible_layouts.Length == 0)
            return;

        var visible_columns = visible_layouts.Select(layout => columns[layout.SourceIndex]).ToArray();
        var visible_rows = rows
            .Select(row => visible_layouts.Select(layout => layout.SourceIndex < row.Length ? row[layout.SourceIndex] : "").ToArray())
            .ToArray();
        int color_marker_column = Array.FindIndex(visible_layouts, layout => layout.SourceIndex == 0);
        append_svg_table(
            svg,
            element.Id,
            bounds,
            element.Title,
            visible_columns,
            visible_rows,
            colors,
            visible_layouts.Select(layout => layout.Width).ToArray(),
            color_marker_column);
    }

    private void append_svg_statistic_table(StringBuilder svg, StatisticTableElement element)
    {
        var columns = new[] { "Sample" }.Concat(element.Columns.Select(column => column.Title)).ToArray();
        var group = element.Group ?? element.Columns.Select(column => column.Group).FirstOrDefault(item => item is not null);
        var rows = group is null
            ? Array.Empty<string[]>()
            : group.Samples.Select(sample => statistic_table_row(sample, element.Columns)).ToArray();
        append_svg_table(svg, element.Id, new Rect(0, 0, element.Width, element.Height), element.Title, columns, rows, null);
    }

    private void append_svg_table(
        StringBuilder svg,
        Guid element_id,
        Rect bounds,
        string title,
        IReadOnlyList<string> columns,
        IReadOnlyList<string[]> rows,
        IReadOnlyList<Color?>? row_colors,
        IReadOnlyList<double>? requested_column_widths = null,
        int color_marker_column = -1)
    {
        append_svg_centered_text(svg, title, new Rect(bounds.Left, bounds.Top, bounds.Width, title_space), Colors.Black, bolded: true);
        var table = table_rect_for(bounds);
        int column_count = Math.Max(1, columns.Count);
        var column_widths = requested_column_widths is not null && requested_column_widths.Count == column_count
            ? requested_column_widths.Select(width => Math.Clamp(width, 36, 600)).ToArray()
            : table_column_widths(columns, rows, table.Width);
        Color border_color = gated.Shared.ThemeResources.AppColor("PlotText4");
        Color header_color = gated.Shared.ThemeResources.AppColor("PlotText2");
        Color alternate_color = gated.Shared.ThemeResources.AppColor("PlotText1");
        double table_width = column_widths.Sum();
        double rendered_height = Math.Min(table.Height, table_row_height * (rows.Count + 1));
        string table_clip_id = $"platform-table-{element_id:N}";
        svg.AppendLine($"<defs><clipPath id=\"{table_clip_id}\"><rect x=\"{svg_number(table.X)}\" y=\"{svg_number(table.Y)}\" width=\"{svg_number(table.Width)}\" height=\"{svg_number(table.Height)}\"/></clipPath></defs>");
        svg.AppendLine($"<g clip-path=\"url(#{table_clip_id})\">");
        svg.AppendLine($"<rect x=\"{svg_number(table.Left)}\" y=\"{svg_number(table.Top)}\" width=\"{svg_number(table_width)}\" height=\"{svg_number(rendered_height)}\" fill=\"none\" stroke=\"{svg_color(border_color)}\" stroke-opacity=\"{svg_opacity(border_color)}\" stroke-width=\"0.8\"/>");

        double left = table.Left;
        for (int column = 0; column < column_count; column++)
        {
            var cell = new Rect(left, table.Top, column_widths[column], table_row_height);
            append_svg_table_cell(svg, element_id, -1, column, columns[column], cell, 5, border_color, header_color, bolded: true);
            left += column_widths[column];
        }

        int visible_rows = Math.Min(rows.Count, Math.Max(0, (int)((table.Height - table_row_height) / table_row_height)));
        for (int row = 0; row < visible_rows; row++)
        {
            left = table.Left;
            for (int column = 0; column < column_count; column++)
            {
                var cell = new Rect(left, table.Top + (row + 1) * table_row_height, column_widths[column], table_row_height);
                string value = column < rows[row].Length ? rows[row][column] : "";
                bool has_marker = column == color_marker_column &&
                                  row_colors is not null &&
                                  row < row_colors.Count &&
                                  row_colors[row].HasValue;
                append_svg_table_cell(
                    svg,
                    element_id,
                    row,
                    column,
                    value,
                    cell,
                    has_marker ? 24 : 5,
                    border_color,
                    row % 2 == 1 ? alternate_color : null,
                    bolded: false);
                if (has_marker && row_colors![row] is { } marker_color)
                    svg.AppendLine($"<rect x=\"{svg_number(cell.Left + 6)}\" y=\"{svg_number(cell.Top + 5)}\" width=\"12\" height=\"10\" rx=\"2\" fill=\"{svg_color(marker_color)}\" fill-opacity=\"{svg_opacity(marker_color)}\"/>");
                left += column_widths[column];
            }
        }
        svg.AppendLine("</g>");
    }

    private static void append_svg_table_cell(
        StringBuilder svg,
        Guid element_id,
        int row,
        int column,
        string text,
        Rect cell,
        double left_padding,
        Color border_color,
        Color? fill_color,
        bool bolded)
    {
        string fill_attributes = fill_color is { } color
            ? $"fill=\"{svg_color(color)}\" fill-opacity=\"{svg_opacity(color)}\""
            : "fill=\"none\"";
        svg.AppendLine($"<rect x=\"{svg_number(cell.X)}\" y=\"{svg_number(cell.Y)}\" width=\"{svg_number(cell.Width)}\" height=\"{svg_number(cell.Height)}\" {fill_attributes} stroke=\"{svg_color(border_color)}\" stroke-opacity=\"{svg_opacity(border_color)}\" stroke-width=\"0.8\"/>");
        double available_width = cell.Width - left_padding - 5;
        if (available_width <= 1 || string.IsNullOrEmpty(text))
            return;

        string clip_id = $"table-cell-{element_id:N}-{row + 1}-{column}";
        svg.AppendLine($"<defs><clipPath id=\"{clip_id}\"><rect x=\"{svg_number(cell.Left + left_padding)}\" y=\"{svg_number(cell.Top)}\" width=\"{svg_number(available_width)}\" height=\"{svg_number(cell.Height)}\"/></clipPath></defs>");
        svg.AppendLine($"<text x=\"{svg_number(cell.Left + left_padding)}\" y=\"{svg_number(cell.Center.Y + layout_font_size * 0.36)}\" clip-path=\"url(#{clip_id})\" font-weight=\"{(bolded ? "700" : "400")}\" fill=\"black\">{escape_xml(text)}</text>");
    }

    private static void append_svg_centered_text(StringBuilder svg, string text, Rect band, Color color, bool bolded = false)
    {
        double baseline = band.Center.Y + layout_font_size * 0.36;
        svg.AppendLine($"<text x=\"{svg_number(band.Center.X)}\" y=\"{svg_number(baseline)}\" text-anchor=\"middle\" font-weight=\"{(bolded ? "700" : "400")}\" fill=\"{svg_color(color)}\" fill-opacity=\"{svg_opacity(color)}\">{escape_xml(text)}</text>");
    }

    private static void append_svg_line(StringBuilder svg, double x1, double y1, double x2, double y2, string color, double width) =>
        svg.AppendLine($"<line x1=\"{svg_number(x1)}\" y1=\"{svg_number(y1)}\" x2=\"{svg_number(x2)}\" y2=\"{svg_number(y2)}\" stroke=\"{color}\" stroke-width=\"{svg_number(width)}\"/>");

    private void append_svg_plot_image(StringBuilder svg, PagePlotElement element)
    {
        var bitmap = element.IsHistogram ? create_histogram_bitmap(element) : create_density_bitmap(element);
        if (bitmap is null)
            return;

        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        string encoded = Convert.ToBase64String(stream.ToArray());
        Rect plot = plot_rect_for(new Rect(0, 0, element.Size, element.Size), element.ShowTickLabels);
        svg.AppendLine($"""<image x="{plot.X.ToString(CultureInfo.InvariantCulture)}" y="{plot.Y.ToString(CultureInfo.InvariantCulture)}" width="{plot.Width.ToString(CultureInfo.InvariantCulture)}" height="{plot.Height.ToString(CultureInfo.InvariantCulture)}" href="data:image/png;base64,{encoded}" preserveAspectRatio="none"/>""");
    }

    private void append_svg_element_bitmap(StringBuilder svg, PagePlotElement element)
    {
        var bitmap = get_element_bitmap(element);
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        string encoded = Convert.ToBase64String(stream.ToArray());
        svg.AppendLine($"""<image x="0" y="0" width="{element.Width.ToString(CultureInfo.InvariantCulture)}" height="{element.Height.ToString(CultureInfo.InvariantCulture)}" href="data:image/png;base64,{encoded}" preserveAspectRatio="none"/>""");
    }

    private sealed class ElementContentVisual : Control
    {
        private readonly PageEditorView owner;
        private readonly PagePlotElement element;
        private readonly Size size;
        private readonly double scale;

        public ElementContentVisual(PageEditorView owner, PagePlotElement element, Size size, double scale)
        {
            this.owner = owner;
            this.element = element;
            this.size = size;
            this.scale = scale;
        }

        public override void Render(DrawingContext context)
        {
            using (context.PushTransform(Matrix.CreateScale(scale, scale)))
                owner.draw_page_element_content(context, element, new Rect(size));
        }
    }

    private sealed record DensityGrid(int[,] Density, Color?[,] Colors, int MaxDensity, int TotalCount);

    private sealed record ContourGeometry(IReadOnlyList<ContourSegment> Segments, int Size);

    private readonly record struct ContourSegment(Point Start, Point End);

    private sealed record LayoutCacheWorkItem(PagePlotElement Element, string DensityKey, string ContourKey, bool NeedsContour);

    private sealed record LayoutCacheResult(Guid ElementId, string DensityKey, DensityGrid? Grid, string ContourKey, ContourGeometry? Contour, bool NeedsContour);

    private readonly record struct ScrollbarGeometry(Rect HorizontalTrack, Rect HorizontalThumb, Rect VerticalTrack, Rect VerticalThumb);

    private enum ScrollDragKind
    {
        None,
        Horizontal,
        Vertical
    }

    private enum ResizeCorner
    {
        None,
        TopLeft,
        Top,
        TopRight,
        Right,
        BottomRight,
        Bottom,
        BottomLeft,
        Left
    }
}
