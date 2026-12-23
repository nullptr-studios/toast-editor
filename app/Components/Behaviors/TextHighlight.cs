/**
 * @file TextHighlight.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief Attached properties that paint fuzzy-search matches red inside a TextBlock
 * @ingroup editor_components
 */

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using editor.Components.Elements;

namespace editor.Components.Behaviors;

/**
 * @brief Attached behavior that rebuilds a TextBlock's inlines so the characters matching a search query show bold and red
 *
 * Set both `Text` and `Query` on the TextBlock instead of `TextBlock.Text`. Whenever either changes, the
 * inlines are rebuilt from FuzzyMatcher::Segments(). If the query is blank or doesn't match, you get the
 * plain text back. The Logs view, the start window's project list and the hierarchy filter use it to show
 * why a row matched. The highlight brush is the `Red` resource, with `#ff1659` as a fallback.
 *
 * @code{.xml}
 * <!-- xmlns:b="using:editor.Components.Behaviors", from HierarchyView.axaml -->
 * <TextBlock b:TextHighlight.Text="{Binding Name}"
 *            b:TextHighlight.Query="{Binding Owner.FilterText}" />
 * @endcode
 *
 * @mainthread Like every Avalonia property, set it from the UI thread.
 * @ingroup editor_components
 */
public static class TextHighlight {
	public static readonly AttachedProperty<string?> TextProperty =
		AvaloniaProperty.RegisterAttached<TextBlock, string?>("Text", typeof(TextHighlight));

	public static readonly AttachedProperty<string?> QueryProperty =
		AvaloniaProperty.RegisterAttached<TextBlock, string?>("Query", typeof(TextHighlight));

	static TextHighlight() {
		TextProperty.Changed.AddClassHandler<TextBlock>((tb, _) => Apply(tb));
		QueryProperty.Changed.AddClassHandler<TextBlock>((tb, _) => Apply(tb));
	}

	/**
	 * @brief Sets the attached `Text`
	 * @param o  Target TextBlock
	 * @param v  Text to show
	 */
	public static void SetText(TextBlock o, string? v) {
		o.SetValue(TextProperty, v);
	}

	/**
	 * @brief Reads the attached `Text`
	 * @param o  Target TextBlock
	 * @return The text, or null if unset
	 */
	public static string? GetText(TextBlock o) {
		return o.GetValue(TextProperty);
	}

	/**
	 * @brief Sets the attached `Query`
	 * @param o  Target TextBlock
	 * @param v  Query to highlight
	 */
	public static void SetQuery(TextBlock o, string? v) {
		o.SetValue(QueryProperty, v);
	}

	/**
	 * @brief Reads the attached `Query`
	 * @param o  Target TextBlock
	 * @return The query, or null if unset
	 */
	public static string? GetQuery(TextBlock o) {
		return o.GetValue(QueryProperty);
	}

	/**
	 * @brief Clears and rebuilds @p tb's inlines, one Run per matched or unmatched segment
	 * @param tb  TextBlock to repaint
	 */
	private static void Apply(TextBlock tb) {
		var text = GetText(tb) ?? "";
		var query = GetQuery(tb) ?? "";

		tb.Inlines ??= new InlineCollection();
		tb.Inlines.Clear();

		if (string.IsNullOrWhiteSpace(query) || string.IsNullOrEmpty(text) || FuzzyMatcher.Segments(text, query) is not { } segments) {
			tb.Inlines.Add(new Run(text));
			return;
		}

		var red = ResolveRed();
		foreach (var segment in segments)
			tb.Inlines.Add(segment.IsHighlighted
				? new Run(segment.Text) { Foreground = red, FontWeight = FontWeight.Bold }
				: new Run(segment.Text));
	}

	/**
	 * @brief Looks up the app's `Red` brush for the current theme variant
	 * @return That brush, or a new `#ff1659` brush if the resource is missing
	 */
	private static IBrush ResolveRed() {
		if (Application.Current is { } app &&
		    app.TryGetResource("Red", app.ActualThemeVariant, out var v) && v is IBrush b)
			return b;
		return new SolidColorBrush(Color.Parse("#ff1659"));
	}
}
