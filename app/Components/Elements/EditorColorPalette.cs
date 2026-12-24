/**
 * @file EditorColorPalette.cs
 * @author Xein
 * @date 25 Sep 2026
 * @brief The editor's eight accent hues in three shades, as an Avalonia color palette
 * @ingroup editor_components
 */

// EditorColorPalette.cs
// 24 Sep 2026
//

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace editor.Components.Elements;

/**
 * @brief IColorPalette over the brushes in EditorColors.axaml: Red, Green, Blue, Magenta, Orange, Yellow, Cyan, Beige, each plain, Dark and Bright
 *
 * ColorPickerView shows it as swatches along with Neutrals, so picking an editor color gives you
 * exactly the theme value. Resolve() is also the quickest way to get a theme Color (not a brush) in code.
 *
 * @code
 * var bg = new SolidColorBrush(EditorColorPalette.Resolve("Bg1"));
 * @endcode
 * @ingroup editor_components
 */
public sealed class EditorColorPalette : IColorPalette {
	public static readonly string[] Hues = ["Red", "Green", "Blue", "Magenta", "Orange", "Yellow", "Cyan", "Beige"];
	public static readonly string[] Neutrals = ["Bg1", "Bg2", "Bg3", "Bg4", "Bg5", "TextMuted", "Text"];
	private static readonly string[] s_shadePrefixes = ["", "Dark", "Bright"];

	public static EditorColorPalette Instance { get; } = new();

	public int ColorCount => Hues.Length;
	public int ShadeCount => s_shadePrefixes.Length;

	/**
	 * @param colorIndex  Index into Hues
	 * @param shadeIndex  0 plain, 1 dark, 2 bright
	 * @return The theme color, e.g. "DarkBlue"
	 */
	public Color GetColor(int colorIndex, int shadeIndex) {
		return Resolve(s_shadePrefixes[shadeIndex] + Hues[colorIndex]);
	}

	/**
	 * @brief Looks up a SolidColorBrush resource and returns its color
	 * @param key  Resource key such as "Bg1" or "Orange"
	 * @return The color, or Gray if the key is missing or isn't a solid brush
	 */
	public static Color Resolve(string key) {
		if (Application.Current?.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) == true &&
		    r is ISolidColorBrush brush)
			return brush.Color;
		return Colors.Gray;
	}
}
