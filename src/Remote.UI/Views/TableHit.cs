using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Remote.UI.Views;

internal static class TableHit
{
    public static TItem? Find<TItem>(object? source, Control boundary) where TItem : class
    {
        for (var current = source as Visual; current is not null && current != boundary; current = current.GetVisualParent())
        {
            if (current.DataContext is TItem item)
            {
                return item;
            }

            if (current.GetType().FullName == "TKCode.Arc.TableRow")
            {
                return current.GetType().GetProperty("Item", Type.EmptyTypes)?.GetValue(current) as TItem;
            }
        }

        return null;
    }
}
