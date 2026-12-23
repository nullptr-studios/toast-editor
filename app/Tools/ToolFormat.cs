/**
 * @file ToolFormat.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Number formatting, scale and palette helpers for tool panels
 * @ingroup editor_tools
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace editor.Tools;

/**
 * @brief Formatting helpers, tool view models usually `using static editor.Tools.Format;`
 *
 * Everything formats with the invariant culture, so a German locale doesn't
 * turn `1.5 ms` into `1,5 ms` in some panels and not others.
 *
 * @ingroup editor_tools
 */
public static class Format {
	public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

	/**
	 * @brief Formats a number with the invariant culture
	 * @param v       Value
	 * @param format  .NET format string, e.g. `"0.00"`
	 * @return Text
	 */
	public static string F(double v, string format) => v.ToString(format, Inv);

	/**
	 * @brief Bytes to mebibytes
	 * @param bytes  Byte count
	 * @return Value in MiB
	 */
	public static double MiB(double bytes) => bytes / (1024.0 * 1024.0);

	/**
	 * @brief Nearest-rank percentile (rounded down, no interpolation), sorts a copy every call
	 * @param values    Samples
	 * @param fraction  0..1, e.g. 0.99 for p99
	 * @return The sample at that rank, or 0 for no samples
	 */
	public static double Percentile(IEnumerable<double> values, double fraction) {
		var sorted = values.OrderBy(v => v).ToArray();
		return sorted.Length == 0 ? 0 : sorted[(int)(fraction * (sorted.Length - 1))];
	}

	/**
	 * @brief Picks a round axis maximum with about 15% headroom above @p max
	 *
	 * Steps through 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 times a power of
	 * ten, so the scale holds still while values wobble and the top label
	 * clears the data. Never returns less than 0.05.
	 *
	 * @param max  Largest value to show
	 * @return The axis maximum
	 */
	public static double NiceScale(double max) {
		var target = Math.Max(max * 1.15, 0.05);
		var step = Math.Pow(10, Math.Floor(Math.Log10(target)));
		foreach (var m in new[] { 1.0, 1.2, 1.5, 2.0, 2.5, 3.0, 4.0, 5.0, 6.0, 8.0, 10.0 }) {
			if (m * step >= target) return m * step;
		}

		return 10 * step;
	}

	/**
	 * @brief Draws a 10 pt label on a small rounded backing at the left edge, so plot lines under it stay readable
	 * @param context  Drawing context of the graph
	 * @param text     Label text
	 * @param y        Top of the label, or its bottom when @p below is true
	 * @param fill     Backing color, usually the graph background
	 * @param brush    Text color
	 * @param below    Treat @p y as the bottom edge
	 */
	public static void Label(DrawingContext context, string text, double y, IBrush? fill, IBrush? brush, bool below = false) {
		var formatted = new FormattedText(text, Inv, FlowDirection.LeftToRight, Typeface.Default, 10, brush);
		if (below) y -= formatted.Height;
		context.DrawRectangle(fill, null, new RoundedRect(new Rect(2, y, formatted.Width + 6, formatted.Height), 2));
		context.DrawText(formatted, new Point(5, y));
	}
}

/**
 * @brief Palette declared in XAML resources; colors are picked by index and wrap around
 * @ingroup editor_tools
 */
public sealed class BrushList : List<IBrush> {
	public IBrush? Fallback { get; set; }

	/**
	 * @brief Color for an index
	 * @param index  Any non-negative index; wraps modulo Count
	 * @return The brush
	 */
	public IBrush At(int index) => index >= 0 && Count > 0 ? this[index % Count] : Fallback ?? Brushes.Gray;
}

/**
 * @brief Binding converter from an int to a color of the BrushList passed as ConverterParameter
 * @ingroup editor_tools
 */
public sealed class Pick : IValueConverter {
	public static readonly Pick Instance = new();

	/**
	 * @brief Looks up the color
	 * @param value       Palette index (int)
	 * @param targetType  Ignored
	 * @param parameter   The BrushList
	 * @param culture     Ignored
	 * @return The brush, or UnsetValue if the inputs don't fit
	 */
	public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
		parameter is BrushList list && value is int index ? list.At(index) : AvaloniaProperty.UnsetValue;

	/**
	 * @brief Not supported
	 * @param value       Ignored
	 * @param targetType  Ignored
	 * @param parameter   Ignored
	 * @param culture     Ignored
	 * @return Never returns
	 */
	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
