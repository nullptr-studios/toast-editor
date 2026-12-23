/**
 * @file AssetTreePicker.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief One-call helpers for the folder and asset pickers
 * @ingroup editor_components
 */

using System.Threading.Tasks;
using Avalonia.Controls;

namespace editor.Components.Modals;

/**
 * @brief Opens a picker as a dialog over @p owner and returns the result, or null if canceled
 *
 * @code
 * var folder = await AssetTreePicker.PickFolder(owner, "Move to");
 * var uid = await AssetTreePicker.PickAsset(owner, "material");
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public static class AssetTreePicker {
	/**
	 * @brief Picks a folder under assets
	 * @param owner  Parent window
	 * @param title  Optional window title
	 * @return Folder path or null
	 */
	public static Task<string?> PickFolder(Window owner, string? title = null) {
		var window = new AssetFolderTree();
		if (title is not null) window.Title = title;
		return window.ShowDialog<string?>(owner);
	}

	/**
	 * @brief Picks a folder under artwork
	 * @param owner  Parent window
	 * @param title  Optional window title
	 * @return Folder path or null
	 */
	public static Task<string?> PickArtworkFolder(Window owner, string? title = null) {
		var window = new AssetFolderTree(true);
		if (title is not null) window.Title = title;
		return window.ShowDialog<string?>(owner);
	}

	/**
	 * @brief Picks an asset
	 * @param owner      Parent window
	 * @param assetType  Type to list, or null for all
	 * @param title      Optional window title
	 * @return Asset uid or null
	 */
	public static Task<string?> PickAsset(Window owner, string? assetType = null, string? title = null) {
		var window = new AssetList(assetType);
		if (title is not null) window.Title = title;
		return window.ShowDialog<string?>(owner);
	}
}
