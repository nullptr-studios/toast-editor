/**
 * @file WorkspaceView.axaml.cs
 * @author Xein
 * @date 04 Jun 2026
 * @brief Code-behind for a workspace tab: the toolbar above the viewport and the tool hotkeys
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using editor.Engine;
using editor.Extensions;

namespace editor.Workspace;

/**
 * @brief The content of a workspace tab: toolbar on top, ViewportControl below
 *
 * Viewport rendering and input forwarding live in ViewportControl; toolbar state lives in
 * WorkspaceViewModel. This class builds the two parts of the toolbar that can't be static XAML: the View
 * dropdown (from the engine's debug-view list) and the strip of extension toolbar items.
 * @ingroup editor_workspace
 */
public partial class WorkspaceView : UserControl, IWorkspaceShortcutTarget {
	private WorkspaceViewModel? m_viewModel;

	public WorkspaceView() {
		InitializeComponent();
		AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
		DataContextChanged += (_, _) => BindViewModel(DataContext as WorkspaceViewModel);
		AttachedToVisualTree += (_, _) => {
			EditorExtensionManager.Instance.ExtensionPointsChanged += RebuildExtensionToolbar;
			RebuildExtensionToolbar();
		};
		DetachedFromVisualTree += (_, _) => {
			EditorExtensionManager.Instance.ExtensionPointsChanged -= RebuildExtensionToolbar;
			ExtensionToolbar.Children.Clear();
		};
	}

	/**
	 * @brief Runs the Q/E/R/T/Y/F/G hotkeys for this tab
	 * @param sender Unused
	 * @param e      Key event
	 */
	private void OnShortcut(object? sender, KeyEventArgs e) {
		if (DataContext is WorkspaceViewModel vm) ToolShortcuts.Run(e, vm);
	}

	/**
	 * @brief Switches to a new tab view model and rebuilds the View menu for it
	 * @param vm New view model, or null
	 */
	private void BindViewModel(WorkspaceViewModel? vm) {
		if (m_viewModel is not null) m_viewModel.DebugViews.CollectionChanged -= OnDebugViewsChanged;
		m_viewModel = vm;
		if (m_viewModel is not null) m_viewModel.DebugViews.CollectionChanged += OnDebugViewsChanged;
		RebuildViewModeMenu();
	}

	/**
	 * @brief Rebuilds the View menu when the engine sends a new list
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnDebugViewsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildViewModeMenu();

	private void RebuildViewModeMenu() {
		var items = new List<Control>();
		string? group = null;
		foreach (var view in m_viewModel?.DebugViews ?? []) {
			if (group is not null && view.Group != group) items.Add(new Separator());
			group = view.Group;
			var item = new MenuItem { Header = view.Name, Command = m_viewModel!.SetDebugViewCommand, CommandParameter = view };
			if (!string.IsNullOrEmpty(view.Tooltip)) ToolTip.SetTip(item, view.Tooltip);
			items.Add(item);
		}
		ViewModeButton.Flyout = items.Count > 0 ? new MenuFlyout { ItemsSource = items } : null;
	}

	private void RebuildExtensionToolbar() {
		ExtensionToolbar.Children.Clear();
		foreach (var entry in EditorExtensionManager.Instance.ToolbarItems) {
			try {
				ExtensionToolbar.Children.Add(entry.Create());
			} catch (Exception ex) {
				Log.Warn($"[{entry.ExtensionId}] toolbar item {entry.Id} failed: {ex.Message}");
			}
		}
	}
}

/**
 * @brief Gizmo tool, space and snap hotkeys
 *
 * | Key | Action |
 * |---|---|
 * | Q | Select tool |
 * | E | Translate |
 * | R | Rotate |
 * | T | Scale |
 * | Y | Ruler |
 * | F | toggle world / local space |
 * | G | toggle translate snap |
 * | Shift+G | toggle rotate snap |
 * | Alt+G | toggle scale snap |
 *
 * The main window runs these for the active workspace too, so they work wherever focus is. They're
 * ignored while the game owns input (PlayModeShortcuts::Blocked) and while any viewport is flying, since
 * fly mode uses the same letters for movement.
 * @ingroup editor_workspace
 */
public static class ToolShortcuts {
	/**
	 * @brief Runs the hotkey in @p e against @p vm
	 * @param e  Key event; marked handled when a hotkey matched
	 * @param vm Target tab
	 * @return True if a hotkey ran
	 */
	public static bool Run(KeyEventArgs e, WorkspaceViewModel vm) {
		if (e.Handled || PlayModeShortcuts.Blocked || ViewportControl.AnyEditorFlying) return false;

		var mods = e.KeyModifiers;

		switch (e.Key) {
			case Key.Q when mods == KeyModifiers.None:
				vm.SetToolCommand.Execute("Select");
				break;
			case Key.E when mods == KeyModifiers.None:
				vm.SetToolCommand.Execute("Translate");
				break;
			case Key.R when mods == KeyModifiers.None:
				vm.SetToolCommand.Execute("Rotate");
				break;
			case Key.T when mods == KeyModifiers.None:
				vm.SetToolCommand.Execute("Scale");
				break;
			case Key.Y when mods == KeyModifiers.None:
				vm.SetToolCommand.Execute("Ruler");
				break;
			case Key.F when mods == KeyModifiers.None:
				vm.SetSpaceCommand.Execute(vm.WorldSpace ? "Local" : "World");
				break;
			case Key.G when mods == KeyModifiers.Shift:
				vm.RotateSnapEnabled = !vm.RotateSnapEnabled;
				break;
			case Key.G when mods == KeyModifiers.Alt:
				vm.ScaleSnapEnabled = !vm.ScaleSnapEnabled;
				break;
			case Key.G when mods == KeyModifiers.None:
				vm.TranslateSnapEnabled = !vm.TranslateSnapEnabled;
				break;
			default:
				return false;
		}

		e.Handled = true;
		return true;
	}
}
