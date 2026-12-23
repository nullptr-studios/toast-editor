/**
 * @file SaveFileModal.axaml.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief "Save as" dialog: a name, a folder chosen with the folder picker, and a live path preview
 * @ingroup editor_components
 */

using System;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace editor.Components.Modals;

/**
 * @brief Project-internal save dialog; ShowDialog<string?> returns a virtual path or null, opened through IModalService.ShowSaveFile()
 * @mainthread
 * @ingroup editor_components
 */
public partial class SaveFileModal : Window {
	public SaveFileModal() {
		InitializeComponent();
		DataContext = new SaveFileViewModel();
	}

	/**
	 * @param defaultName  Suggested name, optionally with extension
	 * @param extension    Extension used when the name has none
	 */
	public SaveFileModal(string defaultName, string extension = ".tnode") {
		InitializeComponent();
		var vm = new SaveFileViewModel(defaultName, extension);
		DataContext = vm;
	}

	/**
	 * @brief Selects and focuses the name
	 * @param e  Unused
	 */
	protected override void OnOpened(EventArgs e) {
		base.OnOpened(e);
		NameTextbox.SelectAll();
		NameTextbox.Focus();
	}

	/**
	 * @brief Empty handler left wired from the XAML; the binding does the work
	 * @param sender  Name box
	 * @param e       Unused
	 */
	private void Name_OnTextChanged(object? sender, TextChangedEventArgs e) {
	}

	/**
	 * @brief Opens the folder picker and applies the choice
	 * @param sender  Button
	 * @param e       Unused
	 */
	private async void Folder_OnClick(object? sender, RoutedEventArgs e) {
		var result = await new AssetFolderTree().ShowDialog<string?>(this);
		if (result is not null)
			((SaveFileViewModel)DataContext!).SetFolder(result);
	}

	/**
	 * @brief Closes with the path; a blank name closes with null, same as cancel
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void Save_OnClick(object? sender, RoutedEventArgs e) {
		Close(((SaveFileViewModel)DataContext!).Result());
	}

	/**
	 * @brief Closes with null
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void Cancel_OnClick(object? sender, RoutedEventArgs e) {
		Close(null);
	}
}
