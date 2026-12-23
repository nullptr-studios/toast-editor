/**
 * @file AssetFolderTree.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief Picker window for choosing a folder in the asset (or artwork) tree
 * @ingroup editor_components
 */

namespace editor.Components.Modals;

/**
 * @brief PickerWindow over AssetFolderTreeViewModel; returns the chosen folder path, usually opened through AssetTreePicker
 * @ingroup editor_components
 */
public class AssetFolderTree : PickerWindow {
	public AssetFolderTree(bool useArtwork = false)
		: base(new AssetFolderTreeViewModel(useArtwork)) { }
}
