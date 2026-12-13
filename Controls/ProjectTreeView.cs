using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Controls.Documents;
using Avalonia.Rendering;
using gated.ViewModels;
using Avalonia.Svg.Skia;
using Avalonia.Platform;
using gated.Models;

namespace gated.Controls;

public sealed class ProjectTreeView : Control, ICustomHitTest
{
    public static readonly StyledProperty<INotifyCollectionChanged?> NodesProperty =
        AvaloniaProperty.Register<ProjectTreeView, INotifyCollectionChanged?>(nameof(Nodes));

    public static readonly StyledProperty<ICommand?> SelectNodeCommandProperty =
        AvaloniaProperty.Register<ProjectTreeView, ICommand?>(nameof(SelectNodeCommand));

    public static readonly StyledProperty<ICommand?> ToggleNodeCommandProperty =
        AvaloniaProperty.Register<ProjectTreeView, ICommand?>(nameof(ToggleNodeCommand));

    public static readonly StyledProperty<ICommand?> DropNodeCommandProperty =
        AvaloniaProperty.Register<ProjectTreeView, ICommand?>(nameof(DropNodeCommand));

    private const double top_padding = 2;
    private const double row_height = 25;
    private const double indent_width = 25;
    private const double chevron_width = 21;
    private const double icon_width = 16;
    private const double count_width = 100;
    private const double font_size = 13;
    private INotifyCollectionChanged? subscribed_nodes;
    private ProjectNode[] subscribed_project_nodes = [];
    private ProjectNode? pressed_node;
    private PointerPressedEventArgs? drag_trigger_event;
    private Point pressed_point;
    private bool drag_started;
    private bool pressed_chevron;
    private SampleInsertionDropTarget? active_sample_insertion_target;

    public event EventHandler<ProjectNodeContextRequestedEventArgs>? NodeContextRequested;

    static ProjectTreeView()
    {
        AffectsRender<ProjectTreeView>(
            NodesProperty,
            SelectNodeCommandProperty,
            ToggleNodeCommandProperty,
            DropNodeCommandProperty);

    }

    public ProjectTreeView()
    {
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, (_, e) => drag_over(e));
        DragDrop.AddDragLeaveHandler(this, (_, _) => clear_sample_insertion_hint());
        DragDrop.AddDropHandler(this, (_, e) => drop_node(e));
    }

    public INotifyCollectionChanged? Nodes
    {
        get => GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }

    public ICommand? SelectNodeCommand
    {
        get => GetValue(SelectNodeCommandProperty);
        set => SetValue(SelectNodeCommandProperty, value);
    }

    public ICommand? ToggleNodeCommand
    {
        get => GetValue(ToggleNodeCommandProperty);
        set => SetValue(ToggleNodeCommandProperty, value);
    }

    public ICommand? DropNodeCommand
    {
        get => GetValue(DropNodeCommandProperty);
        set => SetValue(DropNodeCommandProperty, value);
    }

    public ProjectNode? GetNodeAt(Point point) => node_at(point.Y);

    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == NodesProperty)
            resubscribe_nodes();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetPosition(this);
        var node = node_at(point.Y);
        if (node is null)
            return;

        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsRightButtonPressed)
        {
            if (is_context_menu_node(node))
            {
                NodeContextRequested?.Invoke(this, new ProjectNodeContextRequestedEventArgs(node, point));
                e.Handled = true;
            }
            return;
        }

        pressed_node = node;
        drag_trigger_event = e;
        pressed_point = point;
        drag_started = false;

        double chevron_left = 8 + node.Depth * indent_width;
        pressed_chevron = node.HasChildren && point.X >= chevron_left && point.X <= chevron_left + chevron_width + 4;
        if (pressed_chevron)
        {
            if (ToggleNodeCommand?.CanExecute(node) == true)
                ToggleNodeCommand.Execute(node);
        }
        else if (!is_draggable_node(node))
        {
            select_node(node);
        }

        e.Handled = true;
    }

    protected override async void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (pressed_node is null || drag_started || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var point = e.GetPosition(this);
        if (Math.Abs(point.X - pressed_point.X) < 6 && Math.Abs(point.Y - pressed_point.Y) < 6)
            return;

        if (!is_draggable_node(pressed_node))
            return;

        drag_started = true;
        PageEditorView.DraggedProjectNode = pressed_node;
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateText(PageEditorView.ProjectNodePayload(pressed_node)));
        if (drag_trigger_event is not null)
            await DragDrop.DoDragDropAsync(drag_trigger_event, data, DragDropEffects.Copy | DragDropEffects.Move);
        PageEditorView.DraggedProjectNode = null;
        pressed_node = null;
        drag_trigger_event = null;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (pressed_node is not null && !drag_started && !pressed_chevron)
            select_node(pressed_node);
        pressed_node = null;
        drag_trigger_event = null;
        drag_started = false;
        pressed_chevron = false;
    }

    private static bool is_draggable_node(ProjectNode node) =>
        node.Kind is ProjectNodeKind.Gate
            or ProjectNodeKind.GatePopulationSlot
            or ProjectNodeKind.Population
            or ProjectNodeKind.Sample
            or ProjectNodeKind.ControlSample
            or ProjectNodeKind.Group
            or ProjectNodeKind.GateFolder
            or ProjectNodeKind.StatisticDefinition
            or ProjectNodeKind.PlatformOutput
            or ProjectNodeKind.PopulationHierarchy;

    private static bool is_context_menu_node(ProjectNode node) =>
        node.Kind is ProjectNodeKind.Workspace
            or ProjectNodeKind.Metadata
            or ProjectNodeKind.LayoutFolder
            or ProjectNodeKind.Layout
            or ProjectNodeKind.PlatformFolder
            or ProjectNodeKind.Platform
            or ProjectNodeKind.Group
            or ProjectNodeKind.Sample
            or ProjectNodeKind.Population
            or ProjectNodeKind.GateFolder
            or ProjectNodeKind.Gate
            or ProjectNodeKind.GatePopulationSlot
            or ProjectNodeKind.StatisticDefinition
            or ProjectNodeKind.StatisticValue
            or ProjectNodeKind.CompensationFolder
            or ProjectNodeKind.Compensation
            or ProjectNodeKind.ControlFolder
            or ProjectNodeKind.SpilloverCompensation
            or ProjectNodeKind.MassCompensation
            or ProjectNodeKind.SpectralUnmixing
            or ProjectNodeKind.MassNormalization
            or ProjectNodeKind.IndexDemultiplex
            or ProjectNodeKind.ControlSample
            or ProjectNodeKind.Embedding
            or ProjectNodeKind.PopulationHierarchy;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 320 : availableSize.Width;
        double height = top_padding + Math.Max(1, ProjectNodes.Length) * row_height;
        return new Size(width, height);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (subscribed_nodes is not null)
            subscribed_nodes.CollectionChanged -= nodes_collection_changed;
        subscribed_nodes = null;
        unsubscribe_project_nodes();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = Bounds;
        context.FillRectangle(Brushes.Transparent, bounds);

        var nodes = ProjectNodes;
        if (nodes.Length == 0)
        {
            draw_text(context, "No workspace nodes", new Point(10, 6), font_size, app_color("Text5"));
            return;
        }

        for (int index = 0; index < nodes.Length; index++)
            draw_node(context, nodes[index], index, bounds.Width);
        draw_sample_insertion_hint(context, bounds.Width);
    }

    private ProjectNode[] ProjectNodes =>
        Nodes is System.Collections.IEnumerable enumerable
            ? enumerable.OfType<ProjectNode>().ToArray()
            : Array.Empty<ProjectNode>();

    private ProjectNode? node_at(double y)
    {
        int index = (int)Math.Floor((y - top_padding) / row_height);
        var nodes = ProjectNodes;
        if (index < 0 || index >= nodes.Length)
            return null;

        return nodes[index];
    }

    private void select_node(ProjectNode node)
    {
        if (SelectNodeCommand?.CanExecute(node) == true)
            SelectNodeCommand.Execute(node);
    }

    private void drag_over(DragEventArgs e)
    {
        var source = PageEditorView.ResolveDraggedProjectNode(e.DataTransfer);
        var point = e.GetPosition(this);
        var insertion_target = source is null ? null : sample_insertion_drop_target(source, point);
        var target = insertion_target?.Target ?? node_at(point.Y);
        var request = source is null || target is null
            ? null
            : new ProjectNodeDropRequest(source, target, insertion_target?.Index);
        e.DragEffects = request is not null && DropNodeCommand?.CanExecute(request) == true
            ? DragDropEffects.Move
            : DragDropEffects.None;
        set_sample_insertion_hint(e.DragEffects != DragDropEffects.None ? insertion_target : null);
        e.Handled = true;
    }

    private void drop_node(DragEventArgs e)
    {
        var source = PageEditorView.ResolveDraggedProjectNode(e.DataTransfer);
        var point = e.GetPosition(this);
        var insertion_target = source is null ? null : sample_insertion_drop_target(source, point);
        var target = insertion_target?.Target ?? node_at(point.Y);
        if (source is not null && target is not null)
        {
            var request = new ProjectNodeDropRequest(source, target, insertion_target?.Index);
            if (DropNodeCommand?.CanExecute(request) == true)
                DropNodeCommand.Execute(request);
        }

        clear_sample_insertion_hint();
        PageEditorView.DraggedProjectNode = null;
        e.Handled = true;
    }

    private SampleInsertionDropTarget? sample_insertion_drop_target(ProjectNode source, Point point)
    {
        if (source is not { Kind: ProjectNodeKind.Sample, Sample: not null, Group: not null })
            return null;

        var target = node_at(point.Y);
        if (target is not { Kind: ProjectNodeKind.Sample, Sample: not null, Group: not null } ||
            !ReferenceEquals(source.Group, target.Group))
            return null;

        int target_index = target.Group.Samples.IndexOf(target.Sample);
        if (target_index < 0)
            return null;

        int row_index = Array.IndexOf(ProjectNodes, target);
        if (row_index < 0)
            return null;

        bool insert_after = point.Y >= top_padding + row_index * row_height + row_height / 2;
        return new SampleInsertionDropTarget(
            target,
            target_index + (insert_after ? 1 : 0),
            top_padding + row_index * row_height + (insert_after ? row_height : 0));
    }

    private void set_sample_insertion_hint(SampleInsertionDropTarget? target)
    {
        if (Equals(active_sample_insertion_target, target))
            return;
        active_sample_insertion_target = target;
        InvalidateVisual();
    }

    private void clear_sample_insertion_hint() => set_sample_insertion_hint(null);

    private void draw_sample_insertion_hint(DrawingContext context, double width)
    {
        if (active_sample_insertion_target is not { } target)
            return;

        var color = app_color("Theme3");
        double left = 8 + target.Target.Depth * indent_width;
        double right = Math.Max(left + 20, width - 10);
        context.DrawLine(new Pen(new SolidColorBrush(color), 2),
            new Point(left, target.GuideY), new Point(right, target.GuideY));
    }

    private void draw_node(DrawingContext context, ProjectNode node, int index, double width)
    {
        double top = top_padding + index * row_height;
        var row_rect = new Rect(4, top + 1, Math.Max(0, width - 8), row_height - 2);
        Color row_background = gated.Shared.ThemeResources.Color(
            this,
            "AppColorBackground1",
            app_color("Background3"));
        if (node.IsSelected)
        {
            row_background = app_color("Background5");
            context.DrawRectangle(
                new Pen(new SolidColorBrush(app_color("Theme3")), 1.5),
                new Rect(row_rect.Left - 1, row_rect.Top - 1, row_rect.Width + 2, row_rect.Height + 2), 6);

            context.FillRectangle(
                new SolidColorBrush(row_background),
                // new SolidColorBrush(app_color("Theme3")),
                new Rect(row_rect.Left + 1, row_rect.Top + 1, row_rect.Width - 2, row_rect.Height - 2), 4);
        }

        double x = 6 + node.Depth * indent_width;
        if (node.HasChildren)
            draw_chevron(context, new Rect(x, top + 4, 16, 16), node.IsExpanded);

        x += chevron_width;
        draw_icon(context, new Rect(x, top + 4, 16, 16), node);
        x += icon_width + 3;

        double count_left = Math.Max(x + 72, width - count_width + 8);
        double text_left = x + 4;
        var text_rect = new Rect(text_left, top + 3, Math.Max(0, count_left - text_left - 10), row_height - 5);
        draw_fading_text(context, node.Name, text_rect, font_size, app_color("Text3"), row_background);
        if (!string.IsNullOrWhiteSpace(node.CountText))
            draw_text(context, node.CountText, new Point(count_left, top + 4), font_size, app_color("Text4"));
    }

    private void draw_chevron(DrawingContext context, Rect rect, bool expanded)
    {
        var pen = new Pen(new SolidColorBrush(app_color("Text3")), 1.5);
        if (expanded)
        {
            context.DrawImage(gated.Shared.ThemeResources.Icon(this, "chevron-down.svg"), rect);
            return;
        }

        context.DrawImage(gated.Shared.ThemeResources.Icon(this, "chevron-right.svg"), rect);
    }

    private void draw_icon(DrawingContext context, Rect rect, ProjectNode node)
    {
        string icon = node.Kind switch
        {
            ProjectNodeKind.Workspace => "workspace.svg",
            ProjectNodeKind.Metadata => "table-edit.svg",
            ProjectNodeKind.Group => "group.svg",
            ProjectNodeKind.LayoutFolder or ProjectNodeKind.Layout => "table-edit.svg",
            ProjectNodeKind.Embedding => "embedding.svg",
            ProjectNodeKind.PlatformFolder => "platform.svg",
            ProjectNodeKind.Platform => "integration.svg",
            ProjectNodeKind.PlatformOutput => node.PlatformOutput?.Kind == PlatformLayoutOutputKind.Table ? "table-edit.svg" : "embedding.svg",
            ProjectNodeKind.GateFolder => "gates.svg",
            ProjectNodeKind.Gate => "gate.svg",
            ProjectNodeKind.StatisticDefinition => "stats.svg",
            ProjectNodeKind.CompensationFolder => "matrix.svg",
            ProjectNodeKind.Compensation => node.IsAppliedCompensation ? "ok.svg" : "matrix.svg",
            ProjectNodeKind.ControlFolder => "controls.svg",
            ProjectNodeKind.SpilloverCompensation => "matrix.svg",
            ProjectNodeKind.MassCompensation => "matrix.svg",
            ProjectNodeKind.SpectralUnmixing => "spectral.svg",
            ProjectNodeKind.MassNormalization => "normalize.svg",
            ProjectNodeKind.IndexDemultiplex => "subset.svg",
            ProjectNodeKind.ControlSample => "tube.svg",
            ProjectNodeKind.Sample => "tube.svg",
            ProjectNodeKind.Population => "subset.svg",
            ProjectNodeKind.PopulationHierarchy => "stats.svg",
            ProjectNodeKind.StatisticValue => "statistics.svg",
            _ => "unk.svg"
        };

        context.DrawImage(gated.Shared.ThemeResources.Icon(this, icon), rect);
    }

    private void draw_text(DrawingContext context, string text, Point origin, double size, Color color)
    {
        var formatted = create_formatted_text(text, size, color);
        context.DrawText(formatted, origin);
    }

    private void draw_fading_text(DrawingContext context, string text, Rect bounds, double size, Color color, Color row_background)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        using (context.PushClip(bounds))
            context.DrawText(create_formatted_text(text, size, color), bounds.Position);

        var end_rect = new Rect(Math.Max(bounds.Left, bounds.Right - 28), bounds.Top, Math.Min(28, bounds.Width), bounds.Height);
        var fade_color = row_background.A == 0 ? app_color("Background1") : row_background;
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, fade_color.R, fade_color.G, fade_color.B), 0),
                new GradientStop(fade_color, 1)
            }
        };
        context.FillRectangle(brush, end_rect);
    }

    private FormattedText create_formatted_text(string text, double size, Color color) =>
        new(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(
                TextElement.GetFontFamily(this),
                TextElement.GetFontStyle(this),
                TextElement.GetFontWeight(this),
                TextElement.GetFontStretch(this)),
            size,
            new SolidColorBrush(color));

    private Color app_color(string semantic_name) =>
        gated.Shared.ThemeResources.AppColor(this, semantic_name);

    private void resubscribe_nodes()
    {
        if (subscribed_nodes is not null)
            subscribed_nodes.CollectionChanged -= nodes_collection_changed;
        unsubscribe_project_nodes();

        subscribed_nodes = Nodes;
        if (subscribed_nodes is not null)
            subscribed_nodes.CollectionChanged += nodes_collection_changed;
        subscribe_project_nodes();

        InvalidateVisual();
        InvalidateMeasure();
    }

    private void nodes_collection_changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        unsubscribe_project_nodes();
        subscribe_project_nodes();
        InvalidateVisual();
        InvalidateMeasure();
    }

    private void subscribe_project_nodes()
    {
        subscribed_project_nodes = ProjectNodes;
        foreach (var node in subscribed_project_nodes)
            node.PropertyChanged += project_node_property_changed;
    }

    private void unsubscribe_project_nodes()
    {
        foreach (var node in subscribed_project_nodes)
            node.PropertyChanged -= project_node_property_changed;
        subscribed_project_nodes = [];
    }

    private void project_node_property_changed(object? sender, PropertyChangedEventArgs e) =>
        invalidate_tree_layout();

    private void invalidate_tree_layout()
    {
        InvalidateVisual();
        InvalidateMeasure();
    }
}

public sealed class ProjectNodeContextRequestedEventArgs : EventArgs
{
    public ProjectNodeContextRequestedEventArgs(ProjectNode node, Point point)
    {
        Node = node;
        Point = point;
    }

    public ProjectNode Node { get; }
    public Point Point { get; }
}

internal sealed record SampleInsertionDropTarget(
    ProjectNode Target,
    int Index,
    double GuideY);
