/**
 * @file StartWindow.axaml.cs
 * @author Xein
 * @date 28 May 2026
 * @brief The window you see when the editor starts without a project argument
 * @ingroup editor_start
 */

using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace editor.StartWindow;

/**
 * @brief Start window: recent projects, search, New project, Open project and Manage SDKs
 *
 * Code-behind only handles input; StartWindowViewModel does the work.
 * Keyboard: Enter opens the selected project, Delete removes it from the
 * list (after a confirm), Escape in the search box clears it and a second
 * Escape drops focus. Double-click opens a project.
 *
 * App skips this window entirely when it's started with a `.toast` path,
 * which is what double-clicking a project file in Explorer does.
 *
 * @see @ref editor_start
 * @ingroup editor_start
 */
public partial class StartWindow : Window {
	public StartWindow() {
		InitializeComponent();
		Closed += OnWindowClosed;
		Loaded += OnWindowLoaded;

		AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
	}

	/**
	 * @brief Hands the window to the view model (which starts the update checks) and hooks double-click
	 * @param sender  The window
	 * @param e       Unused
	 */
	private void OnWindowLoaded(object? sender, RoutedEventArgs e) {
		if (DataContext is StartWindowViewModel vm) vm.SetWindow(this);
		if (this.FindControl<ListBox>("ProjectListBox") is { } listBox) listBox.DoubleTapped += OnProjectDoubleClicked;
	}

	/**
	 * @brief Saves the project list, so removals made here stick
	 * @param sender  The window
	 * @param e       Unused
	 */
	private void OnWindowClosed(object? sender, EventArgs e) {
		if (DataContext is StartWindowViewModel vm) vm.SaveProjects();
	}

	/**
	 * @brief Opens the double-clicked project
	 * @param sender  The project list box
	 * @param e       Unused
	 */
	private void OnProjectDoubleClicked(object? sender, RoutedEventArgs e) {
		if (sender is ListBox listBox && listBox.SelectedItem is ProjectListItem item)
			if (DataContext is StartWindowViewModel vm)
				vm.OpenProjectFromListCommand.Execute(item);
	}

	/**
	 * @brief Escape in the search box: clear the text, or drop focus if it's already empty
	 * @param sender  Search box
	 * @param e       Key event
	 */
	private void OnSearchKeyDown(object? sender, KeyEventArgs e) {
		if (e.Key != Key.Escape) return;
		if (DataContext is not StartWindowViewModel vm) return;

		e.Handled = true;

		if (string.IsNullOrEmpty(vm.SearchText)) {
			FocusManager?.Focus(null);
			return;
		}

		vm.ResetSearch();
	}

	/**
	 * @brief Delete on the list removes the selected project from it (files stay)
	 * @param sender  Project list box
	 * @param e       Key event
	 */
	private void OnProjectListKeyDown(object? sender, KeyEventArgs e) {
		if (e.Key != Key.Delete) return;
		if (sender is not ListBox { SelectedItem: ProjectListItem item }) return;
		if (DataContext is not StartWindowViewModel vm) return;

		e.Handled = true;
		vm.RemoveProjectCommand.Execute(item);
	}

	/**
	 * @brief Enter anywhere in the window opens the selected project
	 * @param sender  The window
	 * @param e       Key event, tunnelled
	 */
	private void OnWindowKeyDown(object? sender, KeyEventArgs e) {
		if (e.Key != Key.Enter) return;
		if (DataContext is not StartWindowViewModel vm) return;
		if (this.FindControl<ListBox>("ProjectListBox")?.SelectedItem is not ProjectListItem item) return;

		e.Handled = true;
		vm.OpenProjectFromListCommand.Execute(item);
	}
}
