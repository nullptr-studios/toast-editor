/**
 * @file Converters.cs
 * @author Xein
 * @date 14 May 2026
 * @brief Small one-way Avalonia value converters used across the editor's XAML
 *
 * Colors come from theme resource keys (Text, TextMuted, Green, Orange,
 * Red, Bg4 ...) looked up in the dark theme, so renaming a key in the theme
 * silently falls back to white or transparent.
 *
 * @ingroup editor_app
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;

// ReSharper disable once CheckNamespace
namespace editor.Converters;

/**
 * @brief Log severity (uint) to text brush: 0 TextMuted, 1 Green, 2 Orange, 3 and up Red; anything else is white
 * @ingroup editor_app
 */
public class SeverityToColorConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is uint severity) {
			var key = severity switch {
				0 => "TextMuted",
				1 => "Green",
				2 => "Orange",
				_ => "Red"
			};
			return ConverterHelpers.GetBrush(key) ?? Brushes.White;
		}

		return Brushes.White;
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief Severity to the color bar at a log row's edge: 0 transparent, 1 Green, 2 Orange, 3 and up Red
 * @ingroup editor_app
 */
public class SeverityBarColorConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is uint severity) {
			if (severity == 0) return Brushes.Transparent;
			var key = severity switch {
				1 => "Green",
				2 => "Orange",
				_ => "Red"
			};
			return ConverterHelpers.GetBrush(key) ?? Brushes.White;
		}

		return Brushes.White;
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief Severity to a left-to-right fade for the row background: DarkOrange for warnings, DarkRed for errors, transparent otherwise
 * @ingroup editor_app
 */
public class SeverityRowGradientConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is not uint severity) return Brushes.Transparent;

		var colorKey = severity switch {
			2 => "DarkOrange",
			>= 3 => "DarkRed",
			_ => null
		};

		if (colorKey is null || ConverterHelpers.GetBrush(colorKey) is not ISolidColorBrush { Color: var color })
			return Brushes.Transparent;

		return new LinearGradientBrush {
			StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
			EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
			GradientStops = {
				new GradientStop(color, 0.0),
				new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1.0)
			}
		};
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief (enabled, severity) to a filter chip fill: Bg4 when disabled, else 0 Blue, 1 Green, 2 Orange, 3 and up Red
 * @ingroup editor_app
 */
public class SeverityFillConverter : IMultiValueConverter {
	/**
	 * @brief Converts the bound values as the class description says
	 * @param values      Bound values, in binding order
	 * @param targetType  Target property type (unused)
	 * @param parameter   Unused
	 * @param culture     Unused
	 * @return The converted value
	 */
	public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) {
		if (values.Count >= 2 && values[0] is bool enabled && values[1] is uint severity) {
			if (!enabled) return ConverterHelpers.GetBrush("Bg4") ?? Brushes.Transparent;
			var key = severity switch {
				0 => "Blue",
				1 => "Green",
				2 => "Orange",
				_ => "Red"
			};
			return ConverterHelpers.GetBrush(key) ?? Brushes.White;
		}

		return Brushes.Transparent;
	}
}

/**
 * @brief Toggle state to text brush: black on a checked (colored) toggle, Text otherwise
 * @ingroup editor_app
 */
public class ToggleForegroundConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is bool b) return b ? Brushes.Black : ConverterHelpers.GetBrush("Text") ?? Brushes.White;
		return Brushes.White;
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief True to the brush named by ConverterParameter (e.g. "Green"), false to Bg4
 * @ingroup editor_app
 */
public class BoolFillConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is bool b && b && parameter is string key)
			return ConverterHelpers.GetBrush(key) ?? Brushes.White;
		return ConverterHelpers.GetBrush("Bg4") ?? Brushes.Transparent;
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief Severity to message text brush: trace (0) is TextMuted, the rest Text
 * @ingroup editor_app
 */
public class TraceForegroundConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		var key = value is uint severity && severity == 0 ? "TextMuted" : "Text";
		return ConverterHelpers.GetBrush(key) ?? Brushes.White;
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief True to opacity 1.0, false to 0.5; non-bools are 1.0
 * @ingroup editor_app
 */
public class BoolToOpacityConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is bool b) return b ? 1.0 : 0.5;
		return 1.0;
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief Enabled to text brush: Text when true, TextMuted when false
 * @ingroup editor_app
 */
public class EnabledToColorConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is bool b)
			return ConverterHelpers.GetBrush(b ? "Text" : "TextMuted") ?? Brushes.White;
		return Brushes.White;
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief Multiplies a double by the factor in ConverterParameter (invariant culture, e.g. "0.5"), passes anything else through
 * @ingroup editor_app
 */
public class ScaleConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is double d && parameter is string s &&
		    double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var factor))
			return d * factor;
		return value ?? AvaloniaProperty.UnsetValue;
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief True when the bound enum value's name equals the string in ConverterParameter
 * @ingroup editor_app
 */
public class EnumEqualsConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		return value?.ToString() == parameter?.ToString();
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief Compact label for a snap step in the toolbar
 *
 * With ConverterParameter "int" the value is rounded (15.4 gives "15").
 * Otherwise values under 1 drop the leading zero (0.25 gives ".25") and
 * whole values get a trailing dot (1 gives "1.", 2.5 stays "2.5").
 *
 * @ingroup editor_app
 */
public class SnapValueConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is not double d) return value ?? AvaloniaProperty.UnsetValue;
		if (parameter is string s && s == "int")
			return ((int)Math.Round(d)).ToString(CultureInfo.InvariantCulture);
		if (d < 1) return d.ToString("0.00", CultureInfo.InvariantCulture)[1..];
		var text = d.ToString("0.#", CultureInfo.InvariantCulture);
		return text.Contains('.') ? text : text + ".";
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief (active dockable, visible dockables) to the content corner radius: square top-left when the first tab is active, so it joins the tab
 * @ingroup editor_app
 */
public class DockContentCornerRadiusConverter : IMultiValueConverter {
	/**
	 * @brief Converts the bound values as the class description says
	 * @param values      Bound values, in binding order
	 * @param targetType  Target property type (unused)
	 * @param parameter   Unused
	 * @param culture     Unused
	 * @return The converted value
	 */
	public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) {
		if (values.Count >= 2 && values[0] is { } active && values[1] is IEnumerable visible) {
			var items = visible.GetEnumerator();
			try {
				if (items.MoveNext() && ReferenceEquals(active, items.Current))
					return new CornerRadius(0, 8, 8, 8);
			} finally {
				(items as IDisposable)?.Dispose();
			}
		}

		return new CornerRadius(8);
	}
}

/**
 * @brief Dock focus to border brush: Red when focused, Bg5 otherwise
 * @ingroup editor_app
 */
public class DockFocusBrushConverter : IValueConverter {
	/**
	 * @brief Converts the bound value as the class description says
	 * @param value       Bound value
	 * @param targetType  Target property type (unused)
	 * @param parameter   ConverterParameter, where the class uses one
	 * @param culture     Unused; numbers use the invariant culture
	 * @return The converted value
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		return ConverterHelpers.GetBrush(value is true ? "Red" : "Bg5") ?? Brushes.Transparent;
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief File path to a bitmap decoded at 128 px wide, for thumbnails
 *
 * Decodes on the UI thread on every binding update and caches nothing, so
 * keep it off large lists.
 *
 * @ingroup editor_app
 */
public class PathToBitmapConverter : IValueConverter {
	/**
	 * @brief Loads the image
	 * @param value       Absolute file path
	 * @param targetType  Unused
	 * @param parameter   Unused
	 * @param culture     Unused
	 * @return The bitmap, or null when the path is empty, missing or not an image
	 */
	public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) {
		if (value is not string path || path.Length == 0 || !File.Exists(path)) return null;
		try {
			using var stream = File.OpenRead(path);
			return Bitmap.DecodeToWidth(stream, 128);
		} catch {
			return null;
		}
	}

	/**
	 * @brief Not supported; these converters are one-way
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 * @throws NotSupportedException  Always
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) {
		throw new NotSupportedException();
	}
}

/**
 * @brief Theme lookups shared by the converters in this file
 * @ingroup editor_app
 */
file static class ConverterHelpers {
	/**
	 * @brief Brush from the application resources, dark variant
	 * @param key  Resource key
	 * @return The brush, or null when missing
	 */
	internal static IBrush? GetBrush(string key) {
		if (Application.Current?.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) == true)
			return r as IBrush;
		return null;
	}
}

/**
 * @brief Negates a Thickness, for pulling content out over its parent's padding; parameter "Vertical" keeps left and right at 0
 * @ingroup editor_app
 */
public sealed class NegateThicknessConverter : IValueConverter {
	/**
	 * @brief Negates the margin
	 * @param value       Thickness to negate
	 * @param targetType  Unused
	 * @param parameter   "Vertical" to negate only top and bottom
	 * @param culture     Unused
	 * @return The negated thickness, or zero for other values
	 */
	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
		value is Thickness t
			? new Thickness(parameter as string == "Vertical" ? 0 : -t.Left, -t.Top,
				parameter as string == "Vertical" ? 0 : -t.Right, -t.Bottom)
			: default(Thickness);

	/**
	 * @brief Not supported
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
		throw new NotSupportedException();
}
