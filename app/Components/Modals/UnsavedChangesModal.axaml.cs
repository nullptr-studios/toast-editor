/**
 * @file UnsavedChangesModal.axaml.cs
 * @author Xein
 * @date 09 Oct 2026
 * @brief Dialog listing every unsaved document when the editor or a project closes
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace editor.Components.Modals;

/**
 * @brief Answer from UnsavedChangesModal
 * @ingroup editor_components
 */
public enum UnsavedChangesResult {
	Cancel,
	DiscardAll,
	SaveAll
}

/**
 * @brief One unsaved document and how to save or discard it, the modal only lists these; the caller runs Save or Discard
 * @param Kind Short type label ("Node", "Data")
 * @param Name File name shown
 * @param Save Saves it; resolves false if saving failed or was canceled
 * @param Discard Drops the changes
 * @return The item (doxygen reads positional records as functions)
 * @ingroup editor_components
 */
public record UnsavedItem(string Kind, string Name, Func<Task<bool>> Save, Action Discard);

/**
 * @brief Display row for the list
 * @param Name File name
 * @param Kind Type label
 * @return The row (doxygen reads positional records as functions)
 * @ingroup editor_components
 */
public record UnsavedChangesRow(string Name, string Kind);

/**
 * @brief Title, message and rows for UnsavedChangesModal
 * @ingroup editor_components
 */
public class UnsavedChangesViewModel {
	public UnsavedChangesViewModel() : this([new UnsavedItem("Node", "Level_01.tnode", () => Task.FromResult(true), () => { })]) { }

	public UnsavedChangesViewModel(IReadOnlyList<UnsavedItem> items) {
		Rows = items.Select(i => new UnsavedChangesRow(i.Name, i.Kind)).ToList();
		Message = items.Count == 1
			? "There is 1 file with unsaved changes. Save it before closing?"
			: $"There are {items.Count} files with unsaved changes. Save them before closing?";
	}

	public string Title => "Unsaved changes";
	public string Message { get; }
	public IReadOnlyList<UnsavedChangesRow> Rows { get; }
}

/**
 * @brief Save all / Discard all / Cancel over a list of documents, ShowDialog<UnsavedChangesResult> returns the choice
 *
 * @code
 * var result = await new UnsavedChangesModal(items).ShowDialog<UnsavedChangesResult>(owner);
 * if (result == UnsavedChangesResult.SaveAll)
 *     foreach (var item in items) if (!await item.Save()) return;
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public partial class UnsavedChangesModal : Window {
	public UnsavedChangesModal() {
		InitializeComponent();
		DataContext = new UnsavedChangesViewModel();
	}

	public UnsavedChangesModal(IReadOnlyList<UnsavedItem> items) {
		InitializeComponent();
		DataContext = new UnsavedChangesViewModel(items);
	}

	/**
	 * @brief Focuses Save all, so Enter saves
	 * @param e  Unused
	 */
	protected override void OnOpened(EventArgs e) {
		base.OnOpened(e);
		SaveAllButton.Focus();
	}

	/**
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnSaveAll(object? sender, RoutedEventArgs e) {
		Close(UnsavedChangesResult.SaveAll);
	}

	/**
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnDiscardAll(object? sender, RoutedEventArgs e) {
		Close(UnsavedChangesResult.DiscardAll);
	}

	/**
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnCancel(object? sender, RoutedEventArgs e) {
		Close(UnsavedChangesResult.Cancel);
	}
}
