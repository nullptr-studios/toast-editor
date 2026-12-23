/**
 * @file IModalService.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief The editor's standard dialogs behind one interface
 * @ingroup editor_components
 */

using System.Threading.Tasks;

namespace editor.Components.Modals;

/**
 * @brief Answer from the unsaved-changes dialog
 * @ingroup editor_components
 */
public enum SaveChangesResult {
	Cancel,
	Save,
	DontSave
}

/**
 * @brief Message, confirm and save dialogs, all modal to the main window
 *
 * Use these instead of building a Window for a simple question, so every dialog in the editor looks
 * and behaves the same. ModalService is the implementation.
 *
 * @code
 * if (await modals.ShowConfirm("Delete prefab", "This can't be undone.")) Delete();
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public interface IModalService {
	/**
	 * @brief Shows a message with a blue info icon
	 * @param title    Window title
	 * @param message  Body text
	 * @return Completes when closed
	 */
	Task ShowInfo(string title, string message);

	/**
	 * @brief Shows a message with an orange warning icon
	 * @param title    Window title
	 * @param message  Body text
	 * @return Completes when closed
	 */
	Task ShowWarning(string title, string message);

	/**
	 * @brief Shows a message with a red error icon
	 * @param title    Window title
	 * @param message  Body text
	 * @return Completes when closed
	 */
	Task ShowError(string title, string message);

	/**
	 * @brief Asks a yes/no question
	 * @param title    Window title
	 * @param message  Question
	 * @return True for confirm, false for cancel or close
	 */
	Task<bool> ShowConfirm(string title, string message);

	/**
	 * @brief Asks whether to save @p filename before closing it
	 * @param filename  Name shown in the question
	 * @return The choice
	 */
	Task<SaveChangesResult> ShowSaveChanges(string filename);

	/**
	 * @brief Asks for a name and folder to save to
	 * @param defaultPath  Suggested file name; its own extension wins over @p extension
	 * @param extension    Extension to use otherwise
	 * @return A virtual path such as `assets://levels/Level_02.tnode` (spaces become underscores), or null if canceled
	 */
	Task<string?> ShowSaveFile(string defaultPath, string extension = ".tnode");
}
