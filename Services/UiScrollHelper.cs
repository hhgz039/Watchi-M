using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WatchiM.Services;

/// <summary>
/// Shared WPF visual-tree and ListBox scroll centering helper.
/// </summary>
public static class UiScrollHelper
{
    public static void ScrollItemToCenter(
        System.Windows.Controls.ListBox listBox,
        IList items,
        object item,
        bool selectItem = false)
    {
        if (selectItem)
        {
            listBox.SelectedItem = item;
        }
        listBox.ScrollIntoView(item);

        if (FindVisualChild<ScrollViewer>(listBox) is not { } sv || sv.ViewportHeight <= 0)
            return;

        if (VirtualizingPanel.GetScrollUnit(listBox) == ScrollUnit.Pixel)
        {
            try
            {
                listBox.UpdateLayout();
                if (listBox.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container &&
                    container.IsLoaded)
                {
                    System.Windows.Point rel = container.TransformToAncestor(sv).Transform(new System.Windows.Point(0, 0));
                    double target = sv.VerticalOffset + rel.Y - (sv.ViewportHeight - container.ActualHeight) * 0.5;
                    double maxOffset = Math.Max(0.0, sv.ExtentHeight - sv.ViewportHeight);
                    sv.ScrollToVerticalOffset(Math.Clamp(target, 0.0, maxOffset));
                }
            }
            catch
            {
                // Container may still be realizing or detached during rapid collection updates.
            }
            return;
        }

        int index = items.IndexOf(item);
        if (index >= 0)
        {
            double maxOffset = Math.Max(0.0, sv.ExtentHeight - sv.ViewportHeight);
            double centeredOffset = Math.Clamp(index - Math.Floor(sv.ViewportHeight * 0.5), 0.0, maxOffset);
            sv.ScrollToVerticalOffset(centeredOffset);
        }
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            if (FindVisualChild<T>(child) is T nested)
                return nested;
        }
        return null;
    }
}
