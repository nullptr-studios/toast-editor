/**
 * @file HistoryView.axaml.cs
 * @author Xein
 * @date 04 Aug 2026
 * @brief Code-behind for the History panel (the undo graph)
 * @ingroup editor_workspace
 */

using Avalonia.Controls;
using Avalonia.Input;

namespace editor.Workspace;

/**
 * @brief History panel: one row per revision, drawn as a branching graph
 * @see HistoryViewModel
 * @ingroup editor_workspace
 */
public partial class HistoryView : UserControl, IWorkspaceShortcutTarget {
	public HistoryView() {
		InitializeComponent();
	}

	/**
	 * @brief Right-click selects the row (so its context menu acts on it); double-click checks it out
	 * @param sender Row control whose DataContext is a HistoryRowViewModel
	 * @param e      Pointer event; marked handled on double-click
	 */
	private void OnRowPointerPressed(object? sender, PointerPressedEventArgs e) {
		if (sender is not Control { DataContext: HistoryRowViewModel row } control ||
		    DataContext is not HistoryViewModel vm) return;
		var properties = e.GetCurrentPoint(control).Properties;
		if (properties.IsRightButtonPressed) {
			vm.SelectedRevision = row;
			return;
		}

		if (properties.IsLeftButtonPressed && e.ClickCount == 2) {
			vm.Activate(row);
			e.Handled = true;
		}
	}
}
