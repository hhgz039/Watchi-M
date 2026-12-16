using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using WatchiM.Views;
using MenuItem = System.Windows.Controls.MenuItem;

namespace WatchiM.Services;

/// <summary>
/// Shared helper for dragging borderless windows from any non-interactive surface area.
/// </summary>
public static class WindowDragHelper
{
    public static bool CanDragFromSource(object? originalSource)
    {
        if (originalSource is not DependencyObject current)
            return false;

        while (current != null)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Primitives.TextBoxBase
                or PasswordBox
                or Slider
                or System.Windows.Controls.Primitives.ScrollBar
                or Thumb
                or System.Windows.Controls.ComboBox
                or ComboBoxItem
                or ListBoxItem
                or System.Windows.Controls.ListViewItem
                or TabItem
                or TreeViewItem
                or MenuItem
                or ChibiModelControl)
            {
                return false;
            }

            if (current is FrameworkElement fe &&
                (fe.Cursor == System.Windows.Input.Cursors.Hand ||
                 fe.Cursor == System.Windows.Input.Cursors.IBeam ||
                 fe.Cursor == System.Windows.Input.Cursors.SizeNS ||
                 fe.Cursor == System.Windows.Input.Cursors.SizeWE ||
                 fe.Cursor == System.Windows.Input.Cursors.SizeNWSE ||
                 fe.Cursor == System.Windows.Input.Cursors.SizeNESW))
            {
                return false;
            }

            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return true;
    }

    public static void SafeDragMove(Window window)
    {
        if (window.WindowState == WindowState.Maximized || Mouse.LeftButton != MouseButtonState.Pressed)
            return;

        try
        {
            window.DragMove();
        }
        catch
        {
            // Ignore if mouse button was released before DragMove started.
        }
    }
}
