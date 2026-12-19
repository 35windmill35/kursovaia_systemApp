using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TaskPlanner.App.ViewModels;

namespace TaskPlanner.App.Views;

/// <summary>
/// Недельная сетка. Перетаскивание блока — только визуальная часть (сдвиг на время перетаскивания);
/// перевод смещения во время и сохранение — в <see cref="CalendarViewModel.MoveBlockAsync"/>.
/// </summary>
public partial class CalendarView : UserControl
{
    private Point _dragStart;

    public CalendarView() => InitializeComponent();

    private void OnBlockDragStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is not Thumb { DataContext: CalendarBlock { CanDrag: true } } thumb)
            return;
        // Смещение считаем по положению мыши относительно неподвижной сетки — так оно не зависит
        // от того, как Thumb пересчитывает приращения при сдвиге самого элемента.
        _dragStart = Mouse.GetPosition(GridArea);
        thumb.RenderTransform = new TranslateTransform();
        Panel.SetZIndex(ContainerOf(thumb), 100);
    }

    private void OnBlockDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb { DataContext: CalendarBlock { CanDrag: true }, RenderTransform: TranslateTransform t })
            return;
        var p = Mouse.GetPosition(GridArea);
        t.X = p.X - _dragStart.X;
        t.Y = p.Y - _dragStart.Y;
    }

    private async void OnBlockDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is not Thumb { DataContext: CalendarBlock { CanDrag: true } block } thumb)
            return;
        var p = Mouse.GetPosition(GridArea);
        thumb.RenderTransform = Transform.Identity;
        Panel.SetZIndex(ContainerOf(thumb), 0);
        if (!e.Canceled && DataContext is CalendarViewModel vm)
            await vm.MoveBlockAsync(block, p.X - _dragStart.X, p.Y - _dragStart.Y);
    }

    private UIElement ContainerOf(DependencyObject element) =>
        BlockItems.ItemContainerGenerator.ContainerFromItem(((FrameworkElement)element).DataContext) as UIElement ?? (UIElement)element;
}
