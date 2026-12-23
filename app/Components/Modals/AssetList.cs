/**
 * @file AssetList.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief Picker window listing assets, optionally of one type
 * @ingroup editor_components
 */

namespace editor.Components.Modals;

/**
 * @brief PickerWindow over AssetPickerViewModel; returns the chosen asset's uid, AssetBox opens this
 *
 * @code
 * var uid = await new AssetList("texture").ShowDialog<string?>(owner);
 * @endcode
 * @ingroup editor_components
 */
public class AssetList : PickerWindow {
	/**
	 * @param assetType Asset type to list, or null for all
	 * @param extraType A second accepted type, or null
	 * @param schema    For data files: the schema uid they must name, or null for any
	 */
	public AssetList(string? assetType = null, string? extraType = null, string? schema = null)
		: base(new AssetPickerViewModel(assetType, extraType, schema)) { }
}
