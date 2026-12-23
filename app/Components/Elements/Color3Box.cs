/**
 * @file Color3Box.cs
 * @author Xein
 * @date 24 Jun 2026
 * @brief RGB color field with no alpha
 * @ingroup editor_components
 */

namespace editor.Components.Elements;

/**
 * @brief Color field for `vec3` colors: swatch, three draggable channel numbers and a popup picker, no alpha
 *
 * R, G and B are floats, bound separately so they map straight onto a vec3 in the model. Values above
 * 1 are allowed for HDR colors.
 * Everything else is in ColorBoxBase.
 *
 * @code{.xml}
 * <elements:Color3Box Classes="compact-field"
 *                     R="{Binding X, Mode=TwoWay}"
 *                     G="{Binding Y, Mode=TwoWay}"
 *                     B="{Binding Z, Mode=TwoWay}" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class Color3Box : ColorBoxBase {
	protected override bool HasAlpha => false;
}
