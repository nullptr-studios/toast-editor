/**
 * @file LockedFileModal.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief "File locked" modal shown when you save or open a file someone else has locked
 * @ingroup editor_git
 */

using System.Threading.Tasks;
using editor.Components.Modals;
using Lucide.Avalonia;

namespace editor.Git;

/**
 * @brief What to do with edits to a file someone else has locked
 * @ingroup editor_git
 */
public enum LockedSaveChoice {
	Cancel,
	Proceed,
	Discard,
	SaveAs
}

/**
 * @brief The "File locked" dialog: "<file> is locked by <owner>." with three buttons
 * @ingroup editor_git
 */
public static class LockedFileModal {
	/**
	 * @brief Save-time variant: Save As, Discard, Cancel
	 * @param fileName  File name shown
	 * @param owner     Lock holder
	 * @return The choice; Cancel when there's no window to show it over
	 */
	public static Task<LockedSaveChoice> ShowAsync(string fileName, string owner) {
		return Show(new ModalConfig(
			"File locked",
			$"{fileName} is locked by {owner}.",
			ModalButtons.OkNoCancel,
			LucideIconKind.Lock,
			OkLabel: "Save As",
			NoLabel: "Discard",
			OkIcon: LucideIconKind.Save,
			NoIcon: LucideIconKind.Trash2), LockedSaveChoice.Discard, LockedSaveChoice.Cancel);
	}

	/**
	 * @brief Open-time variant: Save As, Open anyway, Cancel
	 * @param fileName  File name shown
	 * @param owner     Lock holder
	 * @return The choice; "Open anyway" and no window both give Proceed
	 */
	public static Task<LockedSaveChoice> ShowOpenAsync(string fileName, string owner) {
		return Show(new ModalConfig(
			"File locked",
			$"{fileName} is locked by {owner}.",
			ModalButtons.OkNoCancel,
			LucideIconKind.Lock,
			OkLabel: "Save As",
			NoLabel: "Open anyway",
			OkIcon: LucideIconKind.Save,
			NoIcon: LucideIconKind.FolderOpen), LockedSaveChoice.Proceed, LockedSaveChoice.Proceed);
	}

	/**
	 * @brief Shows a three-button modal and maps OK to SaveAs, No to @p no, and close/Cancel to Cancel
	 * @param config    Modal text and buttons
	 * @param no        Choice for the No button
	 * @param noWindow  Choice when there's no window to show over
	 * @return The choice
	 */
	private static async Task<LockedSaveChoice> Show(ModalConfig config, LockedSaveChoice no, LockedSaveChoice noWindow) {
		var parent = ModalService.FindActiveWindow();
		if (parent is null) return noWindow;

		return await new MessageModal(config).ShowDialog<bool?>(parent) switch {
			true => LockedSaveChoice.SaveAs,
			false => no,
			_ => LockedSaveChoice.Cancel
		};
	}
}
