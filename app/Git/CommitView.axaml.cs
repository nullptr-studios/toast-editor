/**
 * @file CommitView.axaml.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Code-behind of the commit window: list shortcuts and per-selection buttons
 * @ingroup editor_git
 */

using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace editor.Git;

/**
 * @brief Commit window content, handles the selection-based actions the view model can't see
 *
 * In Changes: double-click or Enter stages the selection, Delete discards
 * it (with a confirm). In Staged: double-click or Enter unstages.
 *
 * @ingroup editor_git
 */
public partial class CommitView : UserControl {
	public CommitView() {
		InitializeComponent();
	}

	private CommitViewModel? Vm => DataContext as CommitViewModel;

	private List<GitFileRow> SelectedUnstaged => UnstagedList.SelectedItems?.OfType<GitFileRow>().ToList() ?? [];
	private List<GitFileRow> SelectedStaged => StagedList.SelectedItems?.OfType<GitFileRow>().ToList() ?? [];

	/**
	 * @brief Double-click in Changes stages the selection
	 * @param sender  List
	 * @param e       Unused
	 */
	private void OnUnstagedDoubleTapped(object? sender, TappedEventArgs e) {
		StageSelected();
	}

	/**
	 * @brief Double-click in Staged unstages the selection
	 * @param sender  List
	 * @param e       Unused
	 */
	private void OnStagedDoubleTapped(object? sender, TappedEventArgs e) {
		UnstageSelected();
	}

	/**
	 * @brief Enter stages, Delete discards, in Changes
	 * @param sender  List
	 * @param e       Key event
	 */
	private void OnUnstagedKeyDown(object? sender, KeyEventArgs e) {
		switch (e.Key) {
			case Key.Enter:
				StageSelected();
				e.Handled = true;
				break;
			case Key.Delete:
				DiscardSelected();
				e.Handled = true;
				break;
		}
	}

	/**
	 * @brief Enter unstages, in Staged
	 * @param sender  List
	 * @param e       Key event
	 */
	private void OnStagedKeyDown(object? sender, KeyEventArgs e) {
		if (e.Key != Key.Enter) return;
		UnstageSelected();
		e.Handled = true;
	}

	/**
	 * @brief Stage button
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnStageClick(object? sender, RoutedEventArgs e) {
		StageSelected();
	}

	/**
	 * @brief Discard button
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnDiscardClick(object? sender, RoutedEventArgs e) {
		DiscardSelected();
	}

	/**
	 * @brief Unstage button
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnUnstageClick(object? sender, RoutedEventArgs e) {
		UnstageSelected();
	}

	private void StageSelected() {
		var rows = SelectedUnstaged;
		if (rows.Count > 0) _ = Vm?.StageAsync(rows);
	}

	private void UnstageSelected() {
		var rows = SelectedStaged;
		if (rows.Count > 0) _ = Vm?.UnstageAsync(rows);
	}

	private void DiscardSelected() {
		var rows = SelectedUnstaged;
		if (rows.Count > 0) _ = Vm?.DiscardAsync(rows);
	}
}
