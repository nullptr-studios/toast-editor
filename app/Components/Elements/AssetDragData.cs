/**
 * @file AssetDragData.cs
 * @author Xein
 * @date 24 Jun 2026
 * @brief Drag formats the asset browser puts on the clipboard when you drag files out of it
 * @ingroup editor_components
 */

using System.Collections.Generic;
using Avalonia.Input;

namespace editor.Components.Elements;

/**
 * @brief One dragged asset
 * @param Uid Asset UID, the value an AssetBox stores
 * @param Type Asset type name, matched against AssetBox::AssetType
 * @param Name Display name
 * @return The payload (doxygen reads positional records as functions)
 * @ingroup editor_components
 */
public record AssetDragRef(string Uid, string Type, string Name);

/**
 * @brief In-process drag formats for assets
 *
 * A drag from the asset browser carries all three: the paths (for moving files between folders), the
 * first asset (for single-value targets like AssetBox and the hierarchy) and every selected asset.
 * Read whichever one your drop target understands.
 * @ingroup editor_components
 */
public static class AssetDragData {
	public static readonly DataFormat<AssetDragRef> Format =
		DataFormat.CreateInProcessFormat<AssetDragRef>("toast-asset");

	public static readonly DataFormat<IReadOnlyList<string>> ItemsFormat =
		DataFormat.CreateInProcessFormat<IReadOnlyList<string>>("toast-asset-items");

	public static readonly DataFormat<IReadOnlyList<AssetDragRef>> MultiFormat =
		DataFormat.CreateInProcessFormat<IReadOnlyList<AssetDragRef>>("toast-assets");
}
