/**
 * @file EditorManager.cs
 * @author Xein
 * @date 28 Jun 2026
 * @brief Static hook the asset browser uses to ask the main window to open an asset
 * @ingroup editor_workspace
 */

using System;
using editor.Assets;

namespace editor.Workspace;

/**
 * @brief Decouples "open this asset" from whoever does the opening
 *
 * The asset browser calls RequestOpen() on double-click; MainWindowViewModel listens and opens a workspace
 * tab for `.tnode` files or the matching asset editor for everything else.
 * @mainthread
 * @ingroup editor_workspace
 */
public static class EditorManager {
	public static event Action<AssetFile>? OpenRequested;

	/**
	 * @brief Asks the main window to open @p file, does nothing if nobody is listening
	 * @param file Asset to open
	 */
	public static void RequestOpen(AssetFile file) {
		OpenRequested?.Invoke(file);
	}
}
