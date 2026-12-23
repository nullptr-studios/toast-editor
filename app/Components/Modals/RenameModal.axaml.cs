/**
 * @file RenameModal.axaml.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief Single text field dialog for renaming, reused for any "enter a name" prompt
 * @ingroup editor_components
 */

using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Lucide.Avalonia;

namespace editor.Components.Modals;

/**
 * @brief Name prompt with configurable title, button text and icon; ShowDialog<string?> returns the trimmed name or null
 *
 * @code
 * var name = await new RenameModal(node.Name).ShowDialog<string?>(owner);
 * var tag = await new RenameModal("", "New tag", "Create", LucideIconKind.Plus, "Tag name").ShowDialog<string?>(owner);
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public partial class RenameModal : Window {
	public RenameModal() : this("") { }

	/**
	 * @brief Sets up the prompt
	 * @param initialName Starting text, selected on open
	 * @param title Window title
	 * @param okLabel Confirm button text
	 * @param okIcon Confirm button icon
	 * @param placeholder Hint shown while the box is empty, or null
	 */
	public RenameModal(
		string initialName,
		string title = "Rename",
		string okLabel = "Rename",
		LucideIconKind okIcon = LucideIconKind.Pencil,
		string? placeholder = null) {
		InitializeComponent();
		NameBox.Text = initialName;
		if (placeholder is not null) NameBox.PlaceholderText = placeholder;
		Title = title;
		OkText.Text = okLabel;
		OkIcon.Kind = okIcon;
	}

	/**
	 * @brief Selects and focuses the text
	 * @param e  Unused
	 */
	protected override void OnOpened(EventArgs e) {
		base.OnOpened(e);
		NameBox.SelectAll();
		NameBox.Focus();
	}

	/**
	 * @brief Closes with the trimmed name; ignored while blank
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnRename(object? sender, RoutedEventArgs e) {
		var name = NameBox.Text?.Trim();
		if (!string.IsNullOrEmpty(name)) Close(name);
	}

	/**
	 * @brief Closes with null
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnCancel(object? sender, RoutedEventArgs e) {
		Close(null);
	}
}
