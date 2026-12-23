/**
 * @file ShortcutScope.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Decides whether a window-level edit shortcut (Ctrl+Z, Ctrl+C...) should go to the workspace
 * @ingroup editor_workspace
 */

using Avalonia;
using Avalonia.VisualTree;

namespace editor.Workspace;

/**
 * @brief Marker for views the window-level edit shortcuts act through
 *
 * WorkspaceView, HierarchyView, InspectorView and HistoryView implement it. If focus is inside one of them,
 * Ctrl+Z and friends act on the workspace; inside an asset editor or a text box elsewhere they don't.
 * @ingroup editor_workspace
 */
public interface IWorkspaceShortcutTarget;

/**
 * @brief Focus test for routing edit shortcuts
 * @ingroup editor_workspace
 */
public static class ShortcutScope {
	/**
	 * @brief Returns true if @p focused sits inside an IWorkspaceShortcutTarget
	 *
	 * Nothing focused (or the window itself) counts as the workspace; a focused text box never does.
	 * @param focused The focused element, usually `TopLevel.FocusManager.GetFocusedElement()`
	 * @return Whether workspace shortcuts should run
	 */
	public static bool TargetsWorkspace(object? focused) {
		if (focused is null or Avalonia.Controls.Window) return true;
		return InsideWorkspaceView(focused);
	}

	/**
	 * @brief Returns true only if @p focused really sits inside an IWorkspaceShortcutTarget
	 *
	 * Stricter than TargetsWorkspace(): no focus doesn't count. Used while the bottom drawer is open, where an
	 * unfocused window may mean you were last in the Asset Browser.
	 * @param focused The focused element
	 * @return Whether focus is in the viewport, Hierarchy, Inspector or History
	 */
	public static bool InsideWorkspaceView(object? focused) {
		// a text box keeps its own editing keys even inside a workspace view: Ctrl+A in the Hierarchy's rename
		// box selects the text instead of opening Add Node, Delete deletes a character, Ctrl+Z undoes typing
		if (focused is Avalonia.Controls.TextBox) return false;
		if (focused is not Visual start) return false;
		for (var visual = start; visual is not null; visual = visual.GetVisualParent()) {
			if (visual is IWorkspaceShortcutTarget) return true;
		}

		return false;
	}
}
