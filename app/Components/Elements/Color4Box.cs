/**
 * @file Color4Box.cs
 * @author Xein
 * @date 24 Jun 2026
 * @brief RGBA color field
 * @ingroup editor_components
 */

using Avalonia;
using Avalonia.Data;

namespace editor.Components.Elements;

/**
 * @brief Color field for `vec4` colors: Color3Box plus an A channel
 *
 * @code{.xml}
 * <elements:Color4Box Classes="compact-field"
 *                     R="{Binding X, Mode=TwoWay}" G="{Binding Y, Mode=TwoWay}"
 *                     B="{Binding Z, Mode=TwoWay}" A="{Binding W, Mode=TwoWay}" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class Color4Box : ColorBoxBase {
	public static readonly StyledProperty<float> AProperty =
		AvaloniaProperty.Register<Color4Box, float>(nameof(A), 1f, defaultBindingMode: BindingMode.TwoWay);

	public float A {
		get => GetValue(AProperty);
		set => SetValue(AProperty, value);
	}

	protected override bool HasAlpha => true;

	protected override float GetAlpha() {
		return A;
	}

	/**
	 * @brief Writes A
	 * @param value  New alpha in 0..1
	 */
	protected override void SetAlpha(float value) {
		A = value;
	}

	/**
	 * @brief Refreshes the swatch and hex when A changes
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == AProperty) RefreshDisplay();
	}
}
