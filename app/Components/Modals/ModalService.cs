/**
 * @file ModalService.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief Default IModalService built on MessageModal and SaveFileModal
 * @ingroup editor_components
 */

using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Lucide.Avalonia;

namespace editor.Components.Modals;

/**
 * @brief Shows MessageModal dialogs owned by the active window
 *
 * Rough edges: the icon colors are hard-coded hex values (\#4a9eff, \#f0a020, \#d04040) rather than
 * the theme's Blue/Orange/Red, and if no window is open the message is shown modeless and the task
 * completes straight away with the default answer (false, or Cancel).
 * @mainthread
 * @ingroup editor_components
 */
public class ModalService : IModalService {
	/**
	 * @brief Shows an OK-only message with a blue info icon
	 * @param title    Heading
	 * @param message  Body
	 * @return Completes when closed
	 */
	public Task ShowInfo(string title, string message) {
		return Show(new ModalConfig(title, message, Icon: LucideIconKind.Info,
			IconColor: new SolidColorBrush(Color.Parse("#4a9eff"))));
	}

	/**
	 * @brief Shows an OK-only message with an orange warning icon
	 * @param title    Heading
	 * @param message  Body
	 * @return Completes when closed
	 */
	public Task ShowWarning(string title, string message) {
		return Show(new ModalConfig(title, message, Icon: LucideIconKind.TriangleAlert,
			IconColor: new SolidColorBrush(Color.Parse("#f0a020"))));
	}

	/**
	 * @brief Shows an OK-only message with a red error icon
	 * @param title    Heading
	 * @param message  Body
	 * @return Completes when closed
	 */
	public Task ShowError(string title, string message) {
		return Show(new ModalConfig(title, message, Icon: LucideIconKind.CircleAlert,
			IconColor: new SolidColorBrush(Color.Parse("#d04040"))));
	}

	/**
	 * @brief Asks OK/Cancel
	 * @param title    Heading
	 * @param message  Body
	 * @return True only for OK
	 */
	public async Task<bool> ShowConfirm(string title, string message) {
		var result = await Show<bool?>(new ModalConfig(title, message,
			ModalButtons.OkCancel,
			LucideIconKind.CircleQuestionMark,
			new SolidColorBrush(Color.Parse("#4a9eff"))));
		return result == true;
	}

	/**
	 * @brief Asks Save / Don't Save / Cancel about one file
	 * @param filename  Name shown in the message
	 * @return The choice; closing the window counts as Cancel
	 */
	public async Task<SaveChangesResult> ShowSaveChanges(string filename) {
		var result = await Show<bool?>(new ModalConfig(
			"Unsaved changes",
			$"Save changes to \"{filename}\" before closing?",
			ModalButtons.OkNoCancel,
			LucideIconKind.Save,
			new SolidColorBrush(Color.Parse("#4a9eff")),
			"Save"
		));
		return result switch {
			true => SaveChangesResult.Save,
			false => SaveChangesResult.DontSave,
			null => SaveChangesResult.Cancel
		};
	}

	/**
	 * @brief Opens the save-file dialog
	 * @param defaultPath  Suggested virtual path
	 * @param extension    Extension to append
	 * @return Chosen virtual path (spaces become underscores), or null if canceled
	 */
	public async Task<string?> ShowSaveFile(string defaultPath, string extension = ".tnode") {
		var window = new SaveFileModal(defaultPath, extension);
		var owner = FindActiveWindow();
		if (owner is null) return null;
		return await window.ShowDialog<string?>(owner);
	}

	/**
	 * @brief Shows a message and ignores the answer
	 * @param cfg  Dialog settings
	 * @return Completes when closed
	 */
	private Task Show(ModalConfig cfg) {
		return Show<bool?>(cfg);
	}

	/**
	 * @brief Shows a MessageModal over the active window
	 * @tparam T   Result type
	 * @param cfg  Dialog settings
	 * @return The dialog result, or default if there was no window to own it
	 */
	private Task<T?> Show<T>(ModalConfig cfg) {
		var window = new MessageModal(cfg);
		var owner = FindActiveWindow();
		if (owner is not null)
			return window.ShowDialog<T>(owner).ContinueWith(t => (T?)t.Result);
		window.Show();
		return Task.FromResult<T?>(default);
	}

	// prefer the focused window, fall back to anything open
	public static Window? FindActiveWindow() {
		if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
			return desktop.Windows.FirstOrDefault(w => w.IsActive)
				?? desktop.Windows.FirstOrDefault();
		return null;
	}
}
