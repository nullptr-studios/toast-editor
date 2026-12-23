/**
 * @file InspectorView.axaml.cs
 * @author Xein
 * @date 4 Jun 2026
 * @brief Code-behind for the Inspector panel: the inline rename box and clipboard menus
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using editor.Components.Elements;

namespace editor.Workspace;

/**
 * @brief Inspector panel, the field editors are templates in the AXAML; this handles node renaming
 * @see InspectorViewModel
 * @ingroup editor_workspace
 */
public partial class InspectorView : UserControl, IWorkspaceShortcutTarget {
	private InspectorViewModel? m_vm;

	public InspectorView() {
		InitializeComponent();

		NameEditor.KeyDown += OnNameKeyDown;
		NameEditor.LostFocus += OnNameLostFocus;
		DataContextChanged += OnDataContextChanged;

		// asset slots and other buttons here don't take focus, so without this the Asset Browser kept it and
		// Delete pressed after clicking an Inspector slot deleted the browser's selected file
		Focusable = true;
		AddHandler(PointerPressedEvent, OnAnyPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);

		// dropping assets on an asset array (Scripts, say) appends them; a slot inside the array still takes a
		// drop itself and marks it handled, so this only sees drops on the list, its "Empty" text or its button
		DragDrop.SetAllowDrop(this, true);
		AddHandler(DragDrop.DragOverEvent, OnArrayDragOver);
		AddHandler(DragDrop.DropEvent, OnArrayDrop);
	}

	/**
	 * @brief The asset array under a drag, and the dragged assets it would take
	 * @param e Drag event
	 * @param array The array's view model
	 * @param assets Dragged assets, one or several
	 * @return True if the pointer is over an editable asset array and something was dragged from the browser
	 */
	private static bool TryGetArrayDrop(DragEventArgs e, out FieldVM array, out IReadOnlyList<AssetDragRef> assets) {
		array = null!;
		assets = e.DataTransfer.TryGetValue(AssetDragData.MultiFormat) is { Count: > 0 } many ? many
			: e.DataTransfer.TryGetValue(AssetDragData.Format) is { } one ? [one] : [];
		if (assets.Count == 0) return false;
		for (var visual = e.Source as Visual; visual is not null; visual = visual.GetVisualParent()) {
			if (visual is not ArrayBox box) continue;
			if (box.DataContext is not FieldVM { IsArray: true, ArrayElementKind: WidgetKind.AssetRef, ReadOnly: false } vm) return false;
			array = vm;
			return assets.Any(a => AssetBox.Accepts(vm.RefType, a.Type));
		}
		return false;
	}

	/**
	 * @brief Shows the copy cursor over an asset array that takes the dragged assets
	 * @param sender  Unused
	 * @param e       Drag event
	 */
	private void OnArrayDragOver(object? sender, DragEventArgs e) {
		// other drags (reordering rows, nodes onto node slots) are left to their own handlers
		if (e.Handled || !TryGetArrayDrop(e, out _, out _)) return;
		e.DragEffects = DragDropEffects.Copy;
		e.Handled = true;
	}

	/**
	 * @brief Appends the dropped assets to the array under the pointer
	 * @param sender  Unused
	 * @param e       Drop event
	 */
	private void OnArrayDrop(object? sender, DragEventArgs e) {
		if (e.Handled || !TryGetArrayDrop(e, out var array, out var assets)) return;
		array.AppendDroppedAssets(assets);
		e.Handled = true;
	}

	/**
	 * @brief Takes focus on a click anywhere in the Inspector unless something inside it already has it
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnAnyPointerPressed(object? sender, PointerPressedEventArgs e) {
		var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
		if (focused is null || !this.IsVisualAncestorOf(focused)) Focus();
	}

	/**
	 * @brief Moves the PropertyChanged hook to the new view model
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnDataContextChanged(object? sender, EventArgs e) {
		if (m_vm is not null) m_vm.PropertyChanged -= OnVmPropertyChanged;
		m_vm = DataContext as InspectorViewModel;
		if (m_vm is not null) m_vm.PropertyChanged += OnVmPropertyChanged;
	}

	/**
	 * @brief Focuses the rename box and selects its text as soon as editing starts
	 * @param sender The view model
	 * @param e      Only `IsEditingName` changes matter
	 */
	private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName != nameof(InspectorViewModel.IsEditingName) || m_vm?.IsEditingName != true) return;
		Dispatcher.UIThread.Post(() => {
			NameEditor.Focus();
			NameEditor.SelectAll();
		});
	}

	/**
	 * @brief Enter commits the rename, Escape cancels it
	 * @param sender The rename box
	 * @param e      Key event; handled for those two keys
	 */
	private void OnNameKeyDown(object? sender, KeyEventArgs e) {
		if (m_vm is null) return;
		switch (e.Key) {
			case Key.Enter:
				m_vm.CommitRename();
				e.Handled = true;
				break;
			case Key.Escape:
				m_vm.CancelRename();
				e.Handled = true;
				break;
		}
	}

	/**
	 * @brief Clicking away commits the rename, like Enter
	 * @param sender The rename box
	 * @param e      Unused
	 */
	private void OnNameLostFocus(object? sender, RoutedEventArgs e) {
		m_vm?.CommitRename();
	}

	/**
	 * @brief Re-evaluates the async CanExecute of Copy/Paste items before a field's context menu shows
	 *
	 * Paste is only enabled when the clipboard holds a value of the right type, and reading the clipboard
	 * is async in Avalonia, so the menu asks right before it opens.
	 * @param sender The context menu
	 * @param e      Unused
	 */
	private async void OnClipboardContextMenuOpening(object? sender, CancelEventArgs e) {
		if (sender is ContextMenu menu) await AsyncCommandMenu.RefreshAsync(menu);
	}
}
