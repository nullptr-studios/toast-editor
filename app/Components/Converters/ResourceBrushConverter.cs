/**
 * @file ResourceBrushConverter.cs
 * @author Xein
 * @date 25 Jun 2026
 * @brief Converter that turns a resource key string like "Blue" into the matching theme brush
 * @ingroup editor_components
 */

using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Styling;

namespace editor.Components.Converters;

/**
 * @brief One-way converter from a brush resource key (a string) to the brush itself
 *
 * View models that want to pick a color without depending on Avalonia store the key from
 * EditorColors.axaml ("Red", "DarkBlue", ...) and the view converts it. The lookup always uses the Dark
 * theme variant, since that's the only theme the editor ships. Unknown keys give a transparent brush, so
 * a typo shows up as a missing color rather than an exception.
 *
 * @code{.xml}
 * <UserControl.Resources>
 *     <conv:ResourceBrushConverter x:Key="BrushFromKey" />
 * </UserControl.Resources>
 * <Border Background="{Binding Color, Converter={StaticResource BrushFromKey}}" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class ResourceBrushConverter : IValueConverter {
	/**
	 * @brief Looks up @p value as a key in the application resources
	 * @param value Resource key; anything but a string gives Transparent
	 * @param targetType Ignored
	 * @param parameter Ignored
	 * @param culture Ignored
	 * @return The IBrush stored under the key, or Brushes.Transparent
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is string key && Application.Current is { } app
		    && app.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) && r is IBrush b)
			return b;
		return Brushes.Transparent;
	}

	/**
	 * @brief Not supported; the converter is one-way
	 * @param value       Unused
	 * @param targetType  Unused
	 * @param parameter   Unused
	 * @param culture     Unused
	 * @return Never returns
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}
