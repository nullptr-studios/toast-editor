/**
 * @file NewFolderModal.axaml.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief Dialog asking for a new folder name
 * @ingroup editor_components
 */

using System;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace editor.Components.Modals;

/**
 * @brief Name prompt; ShowDialog<string?> returns the trimmed name or null
 * @mainthread
 * @ingroup editor_components
 */
public partial class NewFolderModal : Window {
	public NewFolderModal() {
		InitializeComponent();
	}

	/**
	 * @brief Selects and focuses the name box so typing replaces the default
	 * @param e  Unused
	 */
	protected override void OnOpened(EventArgs e) {
		base.OnOpened(e);
		FolderNameBox.SelectAll();
		FolderNameBox.Focus();
	}

	/**
	 * @brief Closes with the name; does nothing while the name is blank
	 * @param sender  Create button
	 * @param e       Unused
	 */
	private void OnCreate(object? sender, RoutedEventArgs e) {
		var name = FolderNameBox.Text?.Trim();
		if (!string.IsNullOrEmpty(name)) Close(name);
	}

	/**
	 * @brief Closes with null
	 * @param sender  Cancel button
	 * @param e       Unused
	 */
	private void OnCancel(object? sender, RoutedEventArgs e) {
		Close(null);
	}
}
