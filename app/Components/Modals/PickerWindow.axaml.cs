/**
 * @file PickerWindow.axaml.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief The searchable picker dialog shared by asset, folder, node and type pickers
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using editor.Assets;
using Lucide.Avalonia;

namespace editor.Components.Modals;

/**
 * @brief Dialog with a search box, a list or tree of items, and Select/Cancel (plus optional extra) buttons
 *
 * ShowDialog<string?> returns PickerViewModel.GetResult() for the accepted item, or null on cancel.
 * Subclasses only pass a view model (AssetList, AssetFolderTree, HierarchyTree, NodeTypeTree).
 *
 * Keyboard: the search box has focus on open. Typing filters; Enter moves to the results (selecting
 * the first); Escape clears the search, or if it's already empty, moves to the results. In the list,
 * Right/Left expand and collapse. Double click accepts a selectable row or toggles a folder.
 * Hovering an item with ThumbnailUid shows its cached thumbnail in a popup; bitmaps load on a worker
 * thread and are disposed when the window closes.
 *
 * Rows that IsSelectable() rejects can't stay selected, so the accept button never sees them.
 * @mainthread
 * @ingroup editor_components
 */
public partial class PickerWindow : Window {
	private readonly Dictionary<string, Bitmap?> m_thumbnails = [];
	private object? m_selected;
	private string? m_hoveredThumbnail;

	public PickerWindow() : this(new EmptyPickerViewModel()) { }

	/**
	 * @brief Placeholder view model for the designer
	 * @ingroup editor_components
	 */
	private sealed class EmptyPickerViewModel : PickerViewModel {
		public override string WindowTitle => "Select";
		public override System.Collections.IEnumerable Items => Array.Empty<object>();

		/**
		 * @brief Does nothing
		 * @param query  Ignored
		 */
		public override void UpdateFilter(string query) { }

		/**
		 * @param selected  Ignored
		 * @return Null
		 */
		public override string? GetResult(object? selected) => null;
	}

	/**
	 * @brief Applies the view model's title and button settings and builds the rows
	 * @param vm  Content
	 */
	protected PickerWindow(PickerViewModel vm) {
		DataContext = vm;
		InitializeComponent();
		ItemsList.DoubleTapped += OnItemsDoubleTapped;
		ItemsList.AddHandler(PointerPressedEvent, OnListPointerPressed, RoutingStrategies.Tunnel);

		Title = vm.WindowTitle;
		AcceptLabel.Text = vm.AcceptLabel;
		AcceptIcon.Kind = vm.AcceptIconKind;

		if (vm.ExtraButtonLabel is { } extraLabel) {
			ExtraButton.IsVisible = true;
			ExtraLabel.Text = extraLabel;
			ExtraIcon.Kind = vm.ExtraIconKind;
		}

		ViewToggleButton.IsVisible = vm.HasViewToggle;
		UpdateViewToggle();
		RebuildRows();
	}

	private PickerViewModel ViewModel => (PickerViewModel)DataContext!;

	/**
	 * @brief Focuses the search box
	 * @param e  Unused
	 */
	protected override void OnOpened(EventArgs e) {
		base.OnOpened(e);
		SearchBox.Focus();
	}

	/**
	 * @brief Hides the thumbnail popup and disposes loaded bitmaps
	 * @param e  Unused
	 */
	protected override void OnClosed(EventArgs e) {
		base.OnClosed(e);
		ThumbnailPopup.IsOpen = false;
		foreach (var bitmap in m_thumbnails.Values) bitmap?.Dispose();
		m_thumbnails.Clear();
	}

	private void RebuildRows() {
		var keep = m_selected;
		var rows = PickerRow.Flatten(ViewModel.Items);
		HideThumbnail();
		ItemsList.ItemsSource = rows;

		var row = keep is null ? null : rows.FirstOrDefault(r => ReferenceEquals(r.Node, keep));
		ItemsList.SelectedItem = row;
		if (row is not null) ItemsList.ScrollIntoView(row);
		else m_selected = null;
	}

	/**
	 * @brief Filters on every keystroke
	 * @param sender  Search box
	 * @param e       Unused
	 */
	private void OnSearchChanged(object? sender, TextChangedEventArgs e) {
		var query = SearchBox.Text ?? "";
		ViewModel.UpdateFilter(query);
		RebuildRows();
	}

	/**
	 * @brief Escape clears or leaves the search; Enter moves to the results
	 * @param sender  Search box
	 * @param e       Key arguments
	 */
	private void OnSearchKeyDown(object? sender, KeyEventArgs e) {
		if (e.Key == Key.Escape) {
			if (!string.IsNullOrEmpty(SearchBox.Text))
				SearchBox.Text = "";
			else
				FocusResults();
			e.Handled = true;
		} else if (e.Key == Key.Enter) {
			FocusResults();
			e.Handled = true;
		}
	}

	private void FocusResults() {
		Dispatcher.UIThread.Post(
			() => {
				if (ItemsList.SelectedItem is null && ItemsList.ItemCount > 0) ItemsList.SelectedIndex = 0;
				ItemsList.Focus();
			},
			DispatcherPriority.Background);
	}

	/**
	 * @brief Switches list and tree mode
	 * @param sender  Toggle button
	 * @param e       Unused
	 */
	private void OnViewToggle(object? sender, RoutedEventArgs e) {
		ViewModel.IsTreeMode = !ViewModel.IsTreeMode;
		UpdateViewToggle();
		RebuildRows();
	}

	private void UpdateViewToggle() {
		var tree = ViewModel.IsTreeMode;
		ViewToggleIcon.Kind = tree ? LucideIconKind.List : LucideIconKind.ListTree;
		ToolTip.SetTip(ViewToggleButton, tree ? "Show as a list" : "Show as folders");
	}

	/**
	 * @brief Tracks the selected item, refusing rows the view model says aren't selectable
	 * @param sender  The list
	 * @param e       Unused
	 */
	private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e) {
		var item = (ItemsList.SelectedItem as PickerRow)?.Node;
		if (!ViewModel.IsSelectable(item)) {
			// folders and other non pickable rows can't stay selected
			if (ItemsList.SelectedItem is not null) ItemsList.SelectedItem = null;
			m_selected = null;
		} else {
			m_selected = item;
		}
	}

	/**
	 * @brief Toggles a row when its `chevron` panel is pressed, before the ListBox selects it
	 * @param sender  The list
	 * @param e       Pointer arguments
	 */
	private void OnListPointerPressed(object? sender, PointerPressedEventArgs e) {
		if ((e.Source as Visual)?.FindAncestorOfType<Panel>(true) is not { } panel || !panel.Classes.Contains("chevron"))
			return;
		if (panel.DataContext is not PickerRow row) return;

		ToggleRow(row);
		e.Handled = true;
	}

	/**
	 * @brief Flips a node's expansion and rebuilds
	 * @param row  Row to toggle
	 */
	private void ToggleRow(PickerRow row) {
		if (!row.HasChildren || row.Node is not IPickerNode node) return;
		node.IsExpanded = !node.IsExpanded;
		RebuildRows();
	}

	/**
	 * @brief Right expands, Left collapses the selected row
	 * @param sender  The list
	 * @param e       Key arguments
	 */
	private void OnListKeyDown(object? sender, KeyEventArgs e) {
		if (e.KeyModifiers != KeyModifiers.None || ItemsList.SelectedItem is not PickerRow row) return;
		if (row.Node is not IPickerNode node || !row.HasChildren) return;

		switch (e.Key) {
			case Key.Right when !node.IsExpanded:
			case Key.Left when node.IsExpanded:
				ToggleRow(row);
				e.Handled = true;
				break;
		}
	}

	/**
	 * @brief Accepts a selectable row, toggles anything else; accept is posted so the tap finishes first
	 * @param sender  The list
	 * @param e       Tap arguments
	 */
	private void OnItemsDoubleTapped(object? sender, TappedEventArgs e) {
		if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext is not PickerRow row) return;

		if (!ViewModel.IsSelectable(row.Node)) {
			ToggleRow(row);
			return;
		}

		m_selected = row.Node;
		Dispatcher.UIThread.Post(() => TryAccept(row.Node), DispatcherPriority.Background);
	}

	/**
	 * @brief Accept button
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnAccept(object? sender, RoutedEventArgs e) {
		TryAccept(m_selected);
	}

	/**
	 * @brief Runs the view model's extra action, then rebuilds in case it added items
	 * @param sender  Button
	 * @param e       Unused
	 */
	private async void OnExtraButton(object? sender, RoutedEventArgs e) {
		await ViewModel.OnExtraButton(this, m_selected);
		RebuildRows();
	}

	/**
	 * @brief Closes with null
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnCancel(object? sender, RoutedEventArgs e) {
		Close(null);
	}

	/**
	 * @brief Closes with the result if the view model produces one
	 * @param selected  Item to accept
	 */
	private void TryAccept(object? selected) {
		if (ViewModel.GetResult(selected) is { } result) Close(result);
	}

	/**
	 * @brief Shows the hovered row's thumbnail, or hides it
	 * @param sender  The list
	 * @param e       Pointer arguments
	 */
	private void OnListPointerMoved(object? sender, PointerEventArgs e) {
		var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true);
		if (item?.DataContext is not PickerRow { ThumbnailUid: { } uid }) {
			HideThumbnail();
			return;
		}

		if (uid == m_hoveredThumbnail) return;
		m_hoveredThumbnail = uid;
		ThumbnailPopup.IsOpen = false;
		_ = ShowThumbnailAsync(uid, item);
	}

	/**
	 * @brief Hides the thumbnail
	 * @param sender  The list
	 * @param e       Unused
	 */
	private void OnListPointerExited(object? sender, PointerEventArgs e) {
		HideThumbnail();
	}

	private void HideThumbnail() {
		m_hoveredThumbnail = null;
		ThumbnailPopup.IsOpen = false;
	}

	/**
	 * @brief Loads (once, off the UI thread) and shows cache://thumbnails/{uid}.png next to @p target
	 * @param uid     Asset uid
	 * @param target  Row to anchor to
	 * @return Completes when shown or skipped
	 */
	private async Task ShowThumbnailAsync(string uid, Control target) {
		if (!m_thumbnails.TryGetValue(uid, out var bitmap)) {
			var path = ProjectContext.IsInitialized
				? Path.Combine(ProjectContext.CachePath, "thumbnails", uid + ".png")
				: null;
			bitmap = path is null ? null : await Task.Run(() => LoadThumbnail(path));
			m_thumbnails[uid] = bitmap;
		}

		// the pointer moved on while it loaded
		if (bitmap is null || m_hoveredThumbnail != uid || !target.IsEffectivelyVisible) return;
		ThumbnailImage.Source = bitmap;
		ThumbnailPopup.PlacementTarget = target;
		ThumbnailPopup.IsOpen = true;
	}

	/**
	 * @param path  PNG path
	 * @return The bitmap, or null if missing or unreadable
	 * @threadsafe
	 */
	private static Bitmap? LoadThumbnail(string path) {
		try {
			return File.Exists(path) ? new Bitmap(path) : null;
		} catch {
			return null;
		}
	}
}
