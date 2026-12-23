/**
 * @file EditorActions.cs
 * @author Xein
 * @date 27 Sep 2026
 * @brief Registry of C# actions behind inspector buttons that need editor-side work
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using editor.Engine;

namespace editor.Workspace;

/**
 * @brief Maps action ids to async C# handlers that run against the selected node
 *
 * Some inspector buttons can't be handled by the engine alone (they open a dialog, bake something, call a
 * extension). The node's reflection exposes an action id; InspectorViewModel calls Invoke() with it, which
 * looks here first and then asks EditorExtensionManager for an extension-registered action. Exceptions are caught
 * and logged, so a failing action never takes the editor down.
 * @mainthread
 * @ingroup editor_workspace
 */
public static class EditorActions {
	private static readonly Dictionary<string, Func<HierarchyElement, Task>> s_actions = new();

	/**
	 * @brief Registers or replaces the handler for @p id
	 * @param id     Action id the node's reflection uses
	 * @param action Handler; gets the selected node
	 * @code
	 * EditorActions.Register("bake_navmesh", async node => {
	 *     await Task.Run(() => Bake(node.Uid));
	 * });
	 * @endcode
	 */
	public static void Register(string id, Func<HierarchyElement, Task> action) {
		s_actions[id] = action;
	}

	/**
	 * @brief Runs the action for @p id without awaiting it, logs a warning if no handler exists
	 * @param id   Action id
	 * @param node Node the action targets
	 */
	public static void Invoke(string id, HierarchyElement node) {
		var action = s_actions.GetValueOrDefault(id) ?? editor.Extensions.EditorExtensionManager.Instance.ActionFor(id);
		if (action is null) {
			Log.Warn($"No editor action registered for '{id}'");
			return;
		}
		_ = RunAsync(id, action, node);
	}

	/**
	 * @brief Awaits @p action and logs `Editor action '<id>' failed: ...` on exception
	 * @param id     Action id, for the log line
	 * @param action Handler
	 * @param node   Target node
	 * @return Completes when the action does
	 */
	private static async Task RunAsync(string id, Func<HierarchyElement, Task> action, HierarchyElement node) {
		try {
			await action(node);
		} catch (Exception ex) {
			Log.Error($"Editor action '{id}' failed: {ex.Message}");
		}
	}
}
