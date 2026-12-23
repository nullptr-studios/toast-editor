/**
 * @file HierarchyView.axaml.cs
 * @author Xein
 * @date 4 Jun 2026
 * @brief Code-behind for the Hierarchy panel: clicks, multi-select, rename, drag-and-drop and auto-scroll
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using editor.Components.Elements;
using editor.Engine;
using Proto.Events;

namespace editor.Workspace;

/**
 * @brief The Hierarchy panel's view
 *
 * Mouse:
 * - click selects one node; Ctrl+click toggles a node in the selection; Shift+click selects a range;
 * - clicking the node that's already the only selection folds/unfolds it (animated by HierarchyExpansion);
 * - right-click selects the node and opens its context menu; right-click on empty space clears the
 *   selection first, so the menu acts on the scene root;
 * - press and move 4 px to drag (not the root, not nodes inside a prefab instance).
 *
 * Drop rules while dragging nodes: the top quarter of a row inserts before it, the bottom quarter after it
 * (a red line shows where), the middle makes the dragged nodes its children (the row highlights). A node
 * can't go into itself or its descendants, and targets that don't accept children refuse. Dropping a
 * `.node` asset from the Asset Browser onto a row spawns it as a child (WorkspaceSpawn).
 *
 * Near the top or bottom 40 px the list auto-scrolls during a drag, and on Windows the mouse wheel still
 * scrolls it (DragWheelHook) even though the OS drag loop swallows wheel events.
 *
 * Renaming: F2, a double-click or the menu starts it; Enter commits (NodeChangeName), Escape cancels, losing focus commits.
 * "root", "world" and "global" are reserved and refused with a warning.
 * @mainthread
 * @ingroup editor_workspace
 */
public partial class HierarchyView : UserControl, IWorkspaceShortcutTarget {
	private static readonly HashSet<string> s_reservedNames = ["root", "world", "global"];

	private HierarchyElement? m_dropTarget;
	private readonly HierarchyRowPress<HierarchyElement> m_rowPress = new();
	private HierarchyViewModel? m_vm;
	private HierarchyElement? m_hoveredItem;
	private readonly HierarchyExpansion m_expansion = new();
	private const double AutoScrollZone = 40;
	private const double AutoScrollMaxStep = 18;
	private const double WheelStep = 48;
	private static readonly TimeSpan s_autoScrollIdle = TimeSpan.FromSeconds(1);
	private readonly DispatcherTimer m_autoScroll = new() { Interval = TimeSpan.FromMilliseconds(16) };
	private Point? m_dragPoint;
	private long m_dragLeftAt;
	private DragWheelHook? m_wheelHook;

	public HierarchyView() {
		InitializeComponent();

		Rows.AddHandler(DragDrop.DragOverEvent, OnDragOver);
		Rows.AddHandler(DragDrop.DropEvent, OnDrop);
		Rows.AddHandler(DragDrop.DragLeaveEvent, (_, _) => {
			ClearDropFeedback();
			m_dragPoint = null;
			m_dragLeftAt = Stopwatch.GetTimestamp();
		});
		m_autoScroll.Tick += OnAutoScrollTick;
	}

	private void BeginAutoScroll() {
		if (!m_autoScroll.IsEnabled) m_autoScroll.Start();
		m_wheelHook ??= DragWheelHook.Start(OnDragWheel);
	}

	private void EndAutoScroll() {
		m_autoScroll.Stop();
		m_wheelHook?.Dispose();
		m_wheelHook = null;
		m_dragPoint = null;
	}

	/**
	 * @brief Scrolls faster the closer the pointer is to the top or bottom edge; stops a second after it left
	 * @param sender Timer
	 * @param e      Unused
	 */
	private void OnAutoScrollTick(object? sender, EventArgs e) {
		if (m_dragPoint is not { } point) {
			// the pointer left
			if (Stopwatch.GetElapsedTime(m_dragLeftAt) > s_autoScrollIdle) EndAutoScroll();
			return;
		}

		var height = RowsScroll.Bounds.Height;
		var step = 0.0;
		if (point.Y < AutoScrollZone) step = -(AutoScrollZone - Math.Max(point.Y, 0)) / AutoScrollZone;
		else if (point.Y > height - AutoScrollZone) step = (Math.Min(point.Y, height) - (height - AutoScrollZone)) / AutoScrollZone;
		if (step != 0) ScrollBy(step * AutoScrollMaxStep);
	}

	/**
	 * @brief Wheel during a drag, from DragWheelHook
	 * @param notches Wheel notches; positive is away from the user
	 */
	private void OnDragWheel(int notches) {
		if (m_dragPoint is not null && notches != 0) ScrollBy(-notches * WheelStep);
	}

	/**
	 * @brief Scrolls the list, clamped to its extent
	 * @param delta Pixels; positive scrolls down
	 */
	private void ScrollBy(double delta) {
		var max = Math.Max(0, RowsScroll.Extent.Height - RowsScroll.Viewport.Height);
		RowsScroll.Offset = RowsScroll.Offset.WithY(Math.Clamp(RowsScroll.Offset.Y + delta, 0, max));
	}

	private HierarchyViewModel? Vm => DataContext as HierarchyViewModel;

	/**
	 * @brief Edit keys for a Hierarchy floated into its own window, which the main window's handler never sees
	 *
	 * Docked, the main window runs them in its tunnel pass and the key arrives here already handled. The rename
	 * box is skipped so typing in it works.
	 * @param e Key event
	 */
	protected override void OnKeyDown(KeyEventArgs e) {
		base.OnKeyDown(e);
		if (e.Handled || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) return;
		EditShortcuts.Run(e, null, null, Vm);
	}

	/**
	 * @brief Moves the event hooks to the new view model and redraws
	 * @param e Event args
	 */
	protected override void OnDataContextChanged(EventArgs e) {
		m_expansion.Complete();
		base.OnDataContextChanged(e);
		if (m_vm is not null) {
			m_vm.HierarchyChanged -= RefreshConnector;
			m_vm.PropertyChanged -= OnVmPropertyChanged;
			m_vm.RenameStarted -= OnRenameStarted;
			m_vm.SelectionSetChanged -= RefreshConnector;
		}

		m_vm = DataContext as HierarchyViewModel;
		m_hoveredItem = null;
		if (m_vm is not null) {
			m_vm.HierarchyChanged += RefreshConnector;
			m_vm.PropertyChanged += OnVmPropertyChanged;
			m_vm.RenameStarted += OnRenameStarted;
			m_vm.SelectionSetChanged += RefreshConnector;
		}

		RefreshConnector();
	}

	/**
	 * @brief Redraws when the primary selection changes
	 * @param sender View model
	 * @param e      Changed property
	 */
	private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName == nameof(HierarchyViewModel.SelectedNode)) RefreshConnector();
	}

	private void RefreshConnector() {
		ClearDropFeedback();
		if (Vm is not { } vm) return;
		Connector.Rows = vm.Rows;
		var selected = -1;
		var extra = new List<int>();
		for (var i = 0; i < vm.Rows.Count; i++) {
			var el = vm.Rows[i];
			el.IsSelected = vm.IsInSelection(el);
			if (ReferenceEquals(el, vm.SelectedNode)) selected = i;
			else if (el.IsSelected) extra.Add(i);
		}

		Connector.ExtraSelected = extra;
		Connector.SelectedIndex = selected;
		Connector.HoveredIndex = m_hoveredItem is null ? -1 : vm.Rows.IndexOf(m_hoveredItem);
	}

	/**
	 * @brief Starts the hover outline for a row
	 * @param sender Row control
	 * @param e      Unused
	 */
	private void OnRowPointerEntered(object? sender, PointerEventArgs e) {
		if (sender is Control { DataContext: HierarchyElement node }) {
			m_hoveredItem = node; Connector.HoveredIndex = node.Index;
		}
	}

	/**
	 * @brief Clears the hover outline if it was this row's
	 * @param sender Row control
	 * @param e      Unused
	 */
	private void OnRowPointerExited(object? sender, PointerEventArgs e) {
		if (sender is Control { DataContext: HierarchyElement node } && ReferenceEquals(node, m_hoveredItem)) {
			m_hoveredItem = null; Connector.HoveredIndex = -1;
		}
	}

	/**
	 * @brief Folds or unfolds a node, animated unless a filter is active (filtered lists jump)
	 * @param node Node to toggle
	 */
	private void AnimateToggle(HierarchyElement node) {
		m_expansion.Complete();
		if (Vm is not { } vm) return;
		if (!string.IsNullOrEmpty(vm.FilterText)) vm.ToggleExpand(node);
		else m_expansion.Toggle(node, vm.Rows, node.IsExpanded, () => vm.ToggleExpand(node), Connector);
	}

	/**
	 * @brief Stops auto-scroll and finishes any animation
	 * @param e Event args
	 */
	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
		EndAutoScroll();
		m_expansion.Complete(); base.OnDetachedFromVisualTree(e);
	}

	/**
	 * @brief Right-click on empty space: clears the selection so the menu targets the root
	 * @param sender Context menu
	 * @param e      Unused
	 */
	private void OnEmptySpaceMenuOpening(object? sender, CancelEventArgs e) {
		if (Vm is { } vm) vm.SelectedNode = null;
	}

	/**
	 * @brief Row press: right selects for the menu, Ctrl toggles, Shift ranges, plain left selects and arms drag/fold
	 * @param sender Row control
	 * @param e      Press event
	 */
	private void OnItemPointerPressed(object? sender, PointerPressedEventArgs e) {
		m_expansion.Complete();
		if (sender is not Control { DataContext: HierarchyElement el } || Vm is not { } vm) return;
		if (!vm.Rows.Contains(el)) return;

		var props = e.GetCurrentPoint(this).Properties;

		if (props.IsRightButtonPressed) {
			// right-click selects then opens menu
			vm.SelectedNode = el;
			Focus();
			return;
		}

		if (!props.IsLeftButtonPressed) return;

		// double-click renames, like F2 (the root and nodes inside a prefab can't be renamed)
		if (e.ClickCount == 2 && e.KeyModifiers == KeyModifiers.None) {
			vm.SelectOnly(el);
			if (vm.RenameCommand.CanExecute(el)) vm.RenameCommand.Execute(el);
			e.Handled = true;
			return;
		}

		// remember the press so a small move can promote to a drag, and a click
		// can fall through to fold/unfold on release
		if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) {
			vm.ToggleInSelection(el);
			Focus();
			return;
		}

		if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) {
			vm.SelectRange(el);
			Focus();
			return;
		}

		var wasSelected = ReferenceEquals(el, vm.SelectedNode) && vm.SelectionCount == 1;
		if (!el.IsInsidePrefab) m_rowPress.Begin(el, e, this, wasSelected);
		if (!vm.IsInSelection(el)) vm.SelectOnly(el);
		Focus();
	}

	/**
	 * @brief Turns a press into a node drag once it moved far enough; cleans up when the drag ends
	 * @param sender Row control
	 * @param e      Move event
	 */
	private async void OnItemPointerMoved(object? sender, PointerEventArgs e) {
		if (m_rowPress.TakeDrag(e, this) is not { } drag || drag.Row.IsRoot) return; // the root cannot be reparented

		var data = new DataTransfer();
		data.Add(DataTransferItem.Create(NodeDragData.Format, drag.Row));
		await DragDrop.DoDragDropAsync(drag.Args, data, DragDropEffects.Copy | DragDropEffects.Move);
		EndAutoScroll();
		SetDropTarget(null);
		Connector.SetDropLine(-1, 0);
	}

	/**
	 * @brief A click (no drag): fold/unfold if the row was already the only selection, else collapse a multi-selection to it
	 * @param sender Row control
	 * @param e      Release event
	 */
	private void OnItemPointerReleased(object? sender, PointerReleasedEventArgs e) {
		if (m_rowPress.TakeClick(e) is not { } click || Vm is not { } vm) return;
		if (click.WasSelected) AnimateToggle(click.Row);
		else if (vm.SelectionCount > 1) vm.SelectOnly(click.Row);
	}

	/**
	 * @brief Scrolls the renamed row into view and focuses its text box with everything selected
	 * @param element Row being renamed
	 */
	private void OnRenameStarted(HierarchyElement element) {
		Dispatcher.UIThread.Post(() => {
			if (!element.IsRenaming || Vm?.Rows.Contains(element) != true) return;
			Rows.ScrollIntoView(element);
			if (Rows.ItemsPanelRoot is not Panel panel) return;
			foreach (var child in panel.Children) {
				if (child.DataContext != element) continue;
				var textBox = child.FindDescendantOfType<TextBox>();
				if (textBox is not null) {
					textBox.Focus();
					textBox.SelectAll();
				}

				break;
			}
		}, DispatcherPriority.Render);
	}

	/**
	 * @brief Enter commits, Escape cancels
	 * @param sender Rename text box
	 * @param e      Key event
	 */
	private void OnRenameKeyDown(object? sender, KeyEventArgs e) {
		if (sender is not TextBox { DataContext: HierarchyElement el }) return;
		if (e.Key == Key.Enter) {
			e.Handled = true;
			CommitRename(el);
		} else if (e.Key == Key.Escape) {
			e.Handled = true;
			el.IsRenaming = false;
		}
	}

	/**
	 * @brief Losing focus commits the rename
	 * @param sender Rename text box
	 * @param e      Unused
	 */
	private void OnRenameCommit(object? sender, RoutedEventArgs e) {
		// LostFocus also fires when IsRenaming is set to false, so skip that case
		if (sender is TextBox { DataContext: HierarchyElement el } && el.IsRenaming)
			CommitRename(el);
	}

	/**
	 * @brief Sends NodeChangeName for a new, trimmed, non-reserved name; the row updates when the engine echoes it
	 * @param el Row
	 */
	private static async void CommitRename(HierarchyElement el) {
		el.IsRenaming = false;
		var name = el.DraftName?.Trim();
		if (string.IsNullOrEmpty(name) || name == el.Name) return;
		if (s_reservedNames.Contains(name)) {
			await App.Modals.ShowWarning("Reserved Name",
				$"'{name}' is a reserved keyword and cannot be used as a node name.");
			return;
		}

		Events.Send(new NodeChangeName { Node = el.Uid, Name = name });
	}

	// the middle of a row reparents; the top/bottom edge reorders
	// ResolveDrop and InsertLine return tuples, which doxygen's C# parser can't match to their docs, so
	// they're kept out of the docs. ResolveDrop: what a drop at the pointer would do (mode + target row).
	// InsertLine: row boundary and depth for the red insertion line.
	private (DropMode mode, HierarchyElement? target) ResolveDrop(DragEventArgs e) {
		if (Vm is not { HasCurrentHierarchy: true } vm) return (DropMode.None, null);
		var position = e.GetPosition(Rows);
		var index = Connector.GetRowAt(position.Y);
		var target = position.X >= 0 && position.X < Rows.Bounds.Width && index >= 0 && index < vm.Rows.Count
			? vm.Rows[index] : null;
		if (target is null) return (DropMode.None, null);
		if (e.DataTransfer.TryGetValue(AssetDragData.Format) is { } asset) {
			return string.Equals(asset.Type, "node", StringComparison.OrdinalIgnoreCase) && target.CanAddChildren
				? (DropMode.Into, target) : (DropMode.None, null);
		}
		var dragged = e.DataTransfer.TryGetValue(NodeDragData.Format);
		if (dragged is not null) dragged = vm.Find(dragged.Uid);
		if (dragged is null || dragged.IsRoot || dragged.IsInsidePrefab ||
		    vm.GetDragSet(dragged).Any(node => HierarchyViewModel.IsSelfOrDescendant(node, target)))
			return (DropMode.None, null);

		if (target.IsRoot) return target.CanAddChildren ? (DropMode.Into, target) : (DropMode.None, null);

		// top quarter = before, bottom quarter = after (only if the parent takes children), middle = into
		var local = e.GetPosition(Rows).Y - Connector.GetRowTop(target.Index);
		if (local < HierarchyConnectorLayer.RowHeight * 0.25 && target.Parent?.CanAddChildren == true) return (DropMode.Before, target);
		if (local > HierarchyConnectorLayer.RowHeight * 0.75 && target.Parent?.CanAddChildren == true) return (DropMode.After, target);
		return target.CanAddChildren ? (DropMode.Into, target) : (DropMode.None, null);
	}

	/**
	 * @brief Updates drop feedback and the cursor (copy for assets, move for nodes) while dragging over the list
	 * @param sender Row list
	 * @param e      Drag event
	 */
	private void OnDragOver(object? sender, DragEventArgs e) {
		m_dragPoint = e.GetPosition(RowsScroll);
		BeginAutoScroll();
		var (mode, target) = ResolveDrop(e);
		e.DragEffects = mode == DropMode.None ? DragDropEffects.None
			: e.DataTransfer.TryGetValue(AssetDragData.Format) is not null ? DragDropEffects.Copy : DragDropEffects.Move;
		e.Handled = true;

		if (mode is DropMode.Before or DropMode.After && target is not null) {
			SetDropTarget(null);
			var (index, depth) = InsertLine(mode, target);
			Connector.SetDropLine(index, depth);
		} else {
			SetDropTarget(mode == DropMode.Into ? target : null);
			Connector.SetDropLine(-1, 0);
		}
	}

	/**
	 * @brief Applies a drop: spawn a dropped node asset into the target (expanding it), or move dragged nodes
	 * @param sender Row list
	 * @param e      Drop event
	 */
	private void OnDrop(object? sender, DragEventArgs e) {
		var (mode, target) = ResolveDrop(e);
		var dragged = e.DataTransfer.TryGetValue(NodeDragData.Format);
		EndAutoScroll();
		SetDropTarget(null);
		Connector.SetDropLine(-1, 0);
		e.Handled = true;

		if (target is not null && mode == DropMode.Into && e.DataTransfer.TryGetValue(AssetDragData.Format) is { } asset) {
			if (!target.IsExpanded) Vm?.ToggleExpand(target);
			Events.Send(new WorkspaceSpawn { Parent = target.Uid, Uid = asset.Uid, IsUri = false });
			return;
		}
		if (dragged is null || target is null || mode == DropMode.None || Vm is not { } vm) return;

		if (mode == DropMode.Into) vm.DropInto(dragged, target);
		else vm.DropBeside(dragged, target, mode == DropMode.After);
	}

	// where to draw the insertion line for a sibling drop
	private (int index, int depth) InsertLine(DropMode mode, HierarchyElement target) {
		if (Vm is not { } vm) return (target.Index, target.Depth);
		if (mode == DropMode.Before) return (target.Index, target.Depth);

		// "after" means after the target's whole visible subtree
		var last = target.Index;
		for (var i = target.Index + 1; i < vm.Rows.Count && vm.Rows[i].Depth > target.Depth; i++)
			last = i;
		return (last + 1, target.Depth);
	}

	/**
	 * @brief Moves the "drop into" highlight to a row
	 * @param row Row, or null to clear
	 */
	private void SetDropTarget(HierarchyElement? row) {
		if (ReferenceEquals(m_dropTarget, row)) return;
		if (m_dropTarget is not null) m_dropTarget.IsDropTarget = false;
		m_dropTarget = row;
		if (m_dropTarget is not null) m_dropTarget.IsDropTarget = true;
	}

	private void ClearDropFeedback() {
		SetDropTarget(null);
		Connector.SetDropLine(-1, 0);
	}

	/**
	 * @brief What a drop at the pointer would do
	 * @ingroup editor_workspace
	 */
	private enum DropMode { None /**< not allowed here */, Into /**< become a child of the row */, Before /**< sibling above the row */, After /**< sibling below the row's subtree */ }
}
