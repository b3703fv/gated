using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace gated.Controls;

public static class PlatformPopulationDropBehavior
{
    public static readonly AttachedProperty<ICommand?> CommandProperty =
        AvaloniaProperty.RegisterAttached<Border, ICommand?>("Command", typeof(PlatformPopulationDropBehavior));

    static PlatformPopulationDropBehavior()
    {
        CommandProperty.Changed.AddClassHandler<Border>(command_changed);
    }

    public static void SetCommand(AvaloniaObject target, ICommand? value) => target.SetValue(CommandProperty, value);
    public static ICommand? GetCommand(AvaloniaObject target) => target.GetValue(CommandProperty);

    private static void command_changed(Border surface, AvaloniaPropertyChangedEventArgs change)
    {
        bool enabled = change.NewValue is ICommand;
        DragDrop.SetAllowDrop(surface, enabled);
        surface.RemoveHandler(DragDrop.DragOverEvent, drag_over);
        surface.RemoveHandler(DragDrop.DropEvent, drop);
        if (!enabled)
            return;
        surface.AddHandler(DragDrop.DragOverEvent, drag_over, RoutingStrategies.Bubble, handledEventsToo: true);
        surface.AddHandler(DragDrop.DropEvent, drop, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static void drag_over(object? sender, DragEventArgs e)
    {
        if (sender is not Border surface || PageEditorView.ResolveDraggedProjectNode(e.DataTransfer) is not { } node)
            return;
        var command = GetCommand(surface);
        e.DragEffects = command?.CanExecute(node) == true ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private static void drop(object? sender, DragEventArgs e)
    {
        if (sender is not Border surface || PageEditorView.ResolveDraggedProjectNode(e.DataTransfer) is not { } node)
            return;
        var command = GetCommand(surface);
        if (command?.CanExecute(node) == true)
            command.Execute(node);
        PageEditorView.DraggedProjectNode = null;
        e.Handled = true;
    }
}
