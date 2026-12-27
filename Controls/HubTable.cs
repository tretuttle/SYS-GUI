using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using WinUI.TableView;
using WinUI.TableView.AutomationPeers;

namespace SysinternalsHub.Controls;

internal static class HubTable
{
    internal static TableViewRow? RowAt(object? source)
        => (source as DependencyObject)?.FindAscendantOrSelf<TableViewRow>();

    private static TableViewColumnHeader? HeadingAt(object? source)
        => (source as DependencyObject)?.FindAscendantOrSelf<TableViewColumnHeader>();

    internal static bool IsInsideButton(object? source)
        => (source as DependencyObject)?.FindAscendantOrSelf<ButtonBase>() is not null;

    internal static void Select(TableView table, int index)
    {
        // Only the row's own peer moves the arrow keys' starting point. SelectedIndex leaves it where it was.
        if (index >= 0 && table.ContainerFromIndex(index) is TableViewRow row
            && FrameworkElementAutomationPeer.CreatePeerForElement(row) is TableViewRowAutomationPeer peer)
        {
            peer.Select();
        }
        else if (table.SelectedIndex != index)
        {
            table.SelectedIndex = index;
        }
    }

    internal static void Filter(TableView table, Predicate<object?>? passes)
    {
        // Clear would make the table start over.
        var filters = table.FilterDescriptions;
        if (passes is null)
        {
            if (filters.Count > 0) filters.RemoveAt(0);
            return;
        }
        var filter = new FilterDescription(null, passes);
        if (filters.Count == 0) filters.Add(filter);
        else filters[0] = filter;
    }

    internal static async Task<TableViewRow?> BringIntoView(TableView table, int index)
        => index < 0 ? null : await table.ScrollRowIntoView(index);

    internal static async Task FocusRow(TableView table, int index, Control fallback)
    {
        if (await BringIntoView(table, index) is { } row && Focus(row, column: null)) return;
        fallback.Focus(FocusState.Programmatic);
    }

    private static async Task SelectAndFocus(TableView table, int index, Control fallback)
    {
        // The row is there to be selected through only once it has been scrolled to.
        await BringIntoView(table, index);
        Select(table, index);
        await FocusRow(table, index, fallback);
    }

    internal static bool Focus(TableViewRow row, TableViewColumn? column)
    {
        if (column is not null && row.Cells.FirstOrDefault(cell => cell.Column == column) is { } cell
            && cell.Focus(FocusState.Programmatic))
        {
            return true;
        }

        return row.Focus(FocusState.Programmatic)
            || row.Cells.FirstOrDefault(cell => cell.Visibility == Visibility.Visible)?.Focus(FocusState.Programmatic) == true;
    }

    internal static TableViewColumn? FocusedColumn(UIElement within)
        => within.XamlRoot is { } root
            && (FocusManager.GetFocusedElement(root) as DependencyObject)?.FindAscendantOrSelf<TableViewCell>() is { } cell
                ? cell.Column
                : null;

    /// <summary>
    /// Calls open with the item of the row that is double-clicked. Cells mark a double-click handled before the
    /// table sees it, so the handler takes handled ones too. A double-click on a button in a row belongs to the button.
    /// </summary>
    internal static void OpenOnDoubleClick(TableView table, Func<object, Task> open)
        => table.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler(async (_, e) =>
        {
            if (IsInsideButton(e.OriginalSource) || RowAt(e.OriginalSource)?.Content is not { } item) return;
            e.Handled = true;
            await open(item);
        }), handledEventsToo: true);

    /// <summary>
    /// Keys on a focused heading. Enter and Space sort by it, as a click does. Left and Right move between headings,
    /// and Down goes to the highlighted row, or to the first row when none is. Without this the table would take the
    /// arrows as a move of the highlight. Returns whether the key was used.
    /// </summary>
    internal static bool HandleHeadingKey(TableView table, KeyRoutedEventArgs e)
    {
        if (HeadingAt(e.OriginalSource) is not { } heading) return false;

        switch (e.Key)
        {
            case VirtualKey.Enter or VirtualKey.Space:
                if (!e.KeyStatus.WasKeyDown && FrameworkElementAutomationPeer.CreatePeerForElement(heading) is IInvokeProvider sort)
                {
                    sort.Invoke();
                }
                break;
            case VirtualKey.Left or VirtualKey.Right:
                FocusManager.TryMoveFocus(
                    e.Key == VirtualKey.Left ? FocusNavigationDirection.Left : FocusNavigationDirection.Right,
                    new FindNextElementOptions { SearchRoot = heading.FindAscendant<TableViewHeaderRow>() ?? (DependencyObject)table });
                break;
            case VirtualKey.Down:
                int index = Math.Max(table.SelectedIndex, 0);
                if (index < table.Items.Count) _ = SelectAndFocus(table, index, heading);
                break;
            case VirtualKey.Up:
                break;
            default:
                return false;
        }

        e.Handled = true;
        return true;
    }
}
