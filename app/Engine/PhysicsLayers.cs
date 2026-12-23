/**
 * @file PhysicsLayers.cs
 * @author Xein
 * @date 12 Oct 2026
 * @brief Names and short labels of the 32 physics layers, read from project settings
 * @ingroup editor_engine
 */

namespace editor.Engine;

/**
 * @brief Reads `physics.layers.N.name` and `physics.layers.N.abbr` settings for layer pickers
 *
 * Layer 0 is always "Default" / "0" and can't be renamed.
 *
 * @ingroup editor_engine
 */
public static class PhysicsLayers {
	public const int Count = 32;
	public const int MaxAbbreviationLength = 3;

	/**
	 * @brief Settings key of a layer's name
	 * @param index  Layer 0 to 31
	 * @return Key
	 */
	public static string NameKey(int index) => $"physics.layers.{index}.name";

	/**
	 * @brief Settings key of a layer's abbreviation
	 * @param index  Layer 0 to 31
	 * @return Key
	 */
	public static string AbbreviationKey(int index) => $"physics.layers.{index}.abbr";

	/**
	 * @brief Display name; "Layer N" when unset
	 * @param index  Layer
	 * @return Name
	 */
	public static string Name(int index) {
		if (index == 0) return "Default";
		var name = ToastSettings.GetString(NameKey(index));
		return string.IsNullOrEmpty(name) ? $"Layer {index}" : name;
	}

	/**
	 * @brief Short label; the index as text when unset
	 * @param index  Layer
	 * @return Abbreviation
	 */
	public static string Abbreviation(int index) {
		if (index == 0) return "0";
		var abbreviation = ToastSettings.GetString(AbbreviationKey(index));
		return string.IsNullOrEmpty(abbreviation) ? index.ToString() : abbreviation;
	}
}
