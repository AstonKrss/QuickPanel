using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QuickPanel.ViewModels;

namespace QuickPanel.Windows;

/// <summary>
/// v1.13：ListBox 分组拖拽排序辅助。
/// 用法：ListBoxItem 上挂 PreviewMouseLeftButtonDown / MouseMove / Drop。
/// </summary>
public static class GroupDragHelper
{
    private static Point _start;
    private static GroupVM? _dragged;

    /// <summary>开始拖拽检测（按下时调用）。</summary>
    public static void OnDown(ListBox list, MouseButtonEventArgs e)
    {
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is not GroupVM g) return;
        _dragged = g;
        _start = e.GetPosition(list);
    }

    /// <summary>移动时若超过阈值则启动 DragDrop。调用方需把 GroupVM 放进 DataObject。</summary>
    public static bool TryStartDrag(ListBox list, MouseEventArgs e)
    {
        if (_dragged is null || e.LeftButton != MouseButtonState.Pressed) return false;
        var pos = e.GetPosition(list);
        if (Math.Abs(pos.X - _start.X) + Math.Abs(pos.Y - _start.Y)
            < SystemParameters.MinimumVerticalDragDistance) return false;

        var dragged = _dragged;
        _dragged = null;
        try
        {
            var data = new DataObject("QuickPanel.Group", dragged);
            DragDrop.DoDragDrop(list, data, DragDropEffects.Move);
        }
        catch { /* 拖拽取消 */ }
        return true;
    }

    /// <summary>拖到上方时插入到目标索引。</summary>
    public static void OnDrop(ListBox list, DragEventArgs e, Action<GroupVM, int> move)
    {
        if (e.Data.GetData("QuickPanel.Group") is not GroupVM dragged) return;
        var target = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (target?.DataContext is not GroupVM targetGroup) return;

        var from = list.Items.IndexOf(dragged);
        var to = list.Items.IndexOf(targetGroup);
        if (from < 0 || to < 0 || from == to) return;

        // 拖到目标上半 → 插到目标前；下半 → 插到目标后
        // v1.41：先按原列表算插入点，再扣除自身被移走造成的索引位移
        var pos = e.GetPosition(target);
        var insertAt = to + (pos.Y > target.ActualHeight / 2 ? 1 : 0);
        if (from < insertAt) insertAt--;
        insertAt = Math.Clamp(insertAt, 0, list.Items.Count - 1);
        if (insertAt == from) return;

        move(dragged, insertAt);
    }

    private static T? FindAncestor<T>(DependencyObject? obj) where T : DependencyObject
    {
        while (obj != null)
        {
            if (obj is T hit) return hit;
            obj = VisualTreeHelper.GetParent(obj);
        }
        return null;
    }
}
