/**
 * @file AsyncCanExecuteCommand.cs
 * @author Xein
 * @date 04 Sep 2026
 * @brief Commands whose CanExecute needs async work, and the helper that refreshes them when a context menu opens
 * @ingroup editor_components
 */

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Controls;

namespace editor.Components.Elements;

/**
 * @brief ICommand whose enabled state comes from an async check, such as reading the clipboard
 *
 * ICommand.CanExecute is synchronous, so implementations cache the last answer and raise
 * CanExecuteChanged after RefreshCanExecuteAsync() finishes. The inspector's paste commands
 * (InspectorPasteCommand) work this way: "Paste" is only enabled when the clipboard holds something the
 * field can take.
 * @ingroup editor_components
 */
public interface IAsyncCanExecuteCommand : ICommand {
	/**
	 * @brief Recomputes CanExecute for @p parameter and raises CanExecuteChanged when done
	 * @param parameter The menu item's CommandParameter
	 * @return Task that completes once the new state is cached
	 */
	Task RefreshCanExecuteAsync(object? parameter);
}

/**
 * @brief Refreshes every IAsyncCanExecuteCommand in a context menu as it opens
 *
 * Call Attach() once when you build a menu whose items use async commands. The field controls
 * (AssetBox, NodeBox, ColorBoxBase, DragVectorBoxBase, ArrayBox) do this for their copy/paste menus.
 *
 * @code
 * var menu = new ContextMenu { ItemsSource = items };
 * AsyncCommandMenu.Attach(menu);
 * @endcode
 * @ingroup editor_components
 */
public static class AsyncCommandMenu {
	/**
	 * @brief Subscribes to @p menu's Opening event so its async commands refresh every time
	 * @param menu  Menu to watch
	 */
	public static void Attach(ContextMenu menu) {
		menu.Opening += async (_, _) => await RefreshAsync(menu);
	}

	/**
	 * @brief Refreshes all top-level MenuItem commands in @p menu in parallel
	 *
	 * Submenus aren't walked. The menu opens straight away, so items can flip from disabled to enabled
	 * a moment after it appears.
	 * @param menu Menu whose items to refresh
	 * @return Task that completes when every refresh has
	 */
	public static async Task RefreshAsync(ContextMenu menu) {
		var refreshes = new List<Task>();
		foreach (var item in menu.Items.OfType<MenuItem>())
			if (item.Command is IAsyncCanExecuteCommand command)
				refreshes.Add(command.RefreshCanExecuteAsync(item.CommandParameter));
		await Task.WhenAll(refreshes);
	}
}
