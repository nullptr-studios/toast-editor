/**
 * @file TagStrip.cs
 * @author Xein
 * @date 25 Sep 2026
 * @brief Single-line row of asset tag pills that collapses the ones that don't fit into a "+N" pill
 * @ingroup editor_components
 */

// TagStrip.cs
// 24 Sep 2026
//

using System;
using System.Collections.Generic;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using editor.Assets;
using Lucide.Avalonia;

namespace editor.Components.Elements;

/**
 * @brief Asset tile tag row: small Bg4 pills with a colored dot and the tag name, built in code
 *
 * As many tags as fit are shown in order; the rest become one "+N" pill showing up to 5 of their
 * dots, overlapped. Hovering the strip shows a tooltip with every tag, larger, wrapped at 280 px.
 * With CanRemove and a RemoveCommand, hovering a pill swaps its dot for a 9 px X; clicking that runs
 * RemoveCommand with the AssetTag. The X carries the `tag-remove` class for styling.
 *
 * Pills bind to AssetTag.Name and AssetTag.Brush, so renaming or recoloring a tag updates live; the
 * set of tags is only rebuilt when Tags itself is replaced (it's a list, not watched for changes).
 *
 * @code{.xml}
 * <elements:TagStrip Tags="{Binding Tags}"
 *                    RemoveCommand="{Binding RemoveTagCommand}"
 *                    CanRemove="{Binding CanTag}" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class TagStrip : Panel {
	public const string RemoveClass = "tag-remove";
	private const int MaxOverflowDots = 5;
	private const double DotSize = 6;

	public static readonly StyledProperty<IReadOnlyList<AssetTag>?> TagsProperty =
		AvaloniaProperty.Register<TagStrip, IReadOnlyList<AssetTag>?>(nameof(Tags));

	public static readonly StyledProperty<ICommand?> RemoveCommandProperty =
		AvaloniaProperty.Register<TagStrip, ICommand?>(nameof(RemoveCommand));

	public static readonly StyledProperty<bool> CanRemoveProperty =
		AvaloniaProperty.Register<TagStrip, bool>(nameof(CanRemove), true);

	public static readonly StyledProperty<double> SpacingProperty =
		AvaloniaProperty.Register<TagStrip, double>(nameof(Spacing), 4);

	private readonly List<Control> m_chips = [];
	private readonly Dictionary<int, double> m_overflowWidths = [];
	private readonly StackPanel m_overflowDots;
	private readonly TextBlock m_overflowText;
	private readonly Border m_overflow;
	private int m_overflowCount = -1;
	private int m_visibleCount;

	static TagStrip() {
		AffectsMeasure<TagStrip>(TagsProperty, SpacingProperty);
	}

	public TagStrip() {
		ClipToBounds = true;
		m_overflowDots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = -3 };
		m_overflowText = MakeLabel();
		var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
		content.Children.Add(m_overflowDots);
		content.Children.Add(m_overflowText);
		m_overflow = MakePill(content);
	}

	public IReadOnlyList<AssetTag>? Tags {
		get => GetValue(TagsProperty);
		set => SetValue(TagsProperty, value);
	}

	public ICommand? RemoveCommand {
		get => GetValue(RemoveCommandProperty);
		set => SetValue(RemoveCommandProperty, value);
	}

	public bool CanRemove {
		get => GetValue(CanRemoveProperty);
		set => SetValue(CanRemoveProperty, value);
	}

	public double Spacing {
		get => GetValue(SpacingProperty);
		set => SetValue(SpacingProperty, value);
	}

	/**
	 * @brief Works out how many leading items fit when the rest collapse into an overflow item
	 * @param widths Item widths in order
	 * @param available Width to fit in; infinity fits everything
	 * @param spacing Gap between items
	 * @param overflowWidth Width of the overflow item for a given hidden count
	 * @return Items to show, 0..widths.Count
	 */
	private static int Fit(IReadOnlyList<double> widths, double available, double spacing,
		Func<int, double> overflowWidth) {
		var n = widths.Count;
		if (double.IsInfinity(available)) return n;

		// prefix[k] is the width of the first k items with gaps between them. Then try the most
		// items first and drop one at a time; each try adds the overflow pill for the rest, whose
		// width depends on how many are hidden. Half a pixel of slack absorbs layout rounding.
		var prefix = new double[n + 1];
		for (var i = 0; i < n; i++)
			prefix[i + 1] = prefix[i] + widths[i] + (i > 0 ? spacing : 0);

		for (var k = n; k > 0; k--) {
			var hidden = n - k;
			var total = prefix[k] + (hidden > 0 ? spacing + overflowWidth(hidden) : 0);
			if (total <= available + 0.5) return k;
		}

		return 0;
	}

	/**
	 * @brief Rebuilds pills when Tags, CanRemove or RemoveCommand change
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == TagsProperty || change.Property == CanRemoveProperty ||
		    change.Property == RemoveCommandProperty)
			Rebuild();
	}

	/**
	 * @brief Measures every pill, decides how many fit and fills the overflow pill
	 * @param availableSize  Space offered
	 * @return Width of what's shown by the tallest pill
	 */
	protected override Size MeasureOverride(Size availableSize) {
		var tags = Tags;
		var n = m_chips.Count;
		if (tags is null || n == 0) {
			m_visibleCount = 0;
			return default;
		}

		var widths = new double[n];
		var height = 0.0;
		for (var i = 0; i < n; i++) {
			m_chips[i].Measure(Size.Infinity);
			widths[i] = m_chips[i].DesiredSize.Width;
			height = Math.Max(height, m_chips[i].DesiredSize.Height);
		}

		var spacing = Spacing;
		var visible = Fit(widths, availableSize.Width, spacing, OverflowWidth);
		m_visibleCount = visible;

		var hidden = n - visible;
		SetOverflow(tags, visible);
		m_overflow.Measure(Size.Infinity);

		var width = 0.0;
		for (var i = 0; i < visible; i++) width += widths[i] + (i > 0 ? spacing : 0);
		if (hidden > 0) {
			width += (visible > 0 ? spacing : 0) + m_overflow.DesiredSize.Width;
			height = Math.Max(height, m_overflow.DesiredSize.Height);
		}

		return new Size(width, height);
	}

	/**
	 * @brief Lays shown pills left to right, centered vertically, then the overflow pill
	 *
	 * Hidden pills stay children but are arranged 10000 px past the right edge (ClipToBounds hides
	 * them) instead of being removed, so the next measure doesn't have to rebuild them.
	 * @param finalSize Final size
	 * @return @p finalSize
	 */
	protected override Size ArrangeOverride(Size finalSize) {
		var x = 0.0;
		var spacing = Spacing;
		var parked = finalSize.Width + 10000;

		for (var i = 0; i < m_chips.Count; i++) {
			var chip = m_chips[i];
			var size = chip.DesiredSize;
			if (i < m_visibleCount) {
				chip.Arrange(new Rect(x, (finalSize.Height - size.Height) / 2, size.Width, size.Height));
				x += size.Width + spacing;
			} else {
				chip.Arrange(new Rect(parked, 0, size.Width, size.Height));
			}
		}

		var overflowSize = m_overflow.DesiredSize;
		var overflowX = m_visibleCount < m_chips.Count ? x : parked;
		m_overflow.Arrange(new Rect(overflowX, (finalSize.Height - overflowSize.Height) / 2,
			overflowSize.Width, overflowSize.Height));
		return finalSize;
	}

	private void Rebuild() {
		Children.Clear();
		m_chips.Clear();
		m_overflowWidths.Clear();
		m_overflowCount = -1;

		var tags = Tags;
		if (tags is null || tags.Count == 0) {
			ToolTip.SetTip(this, null);
			return;
		}

		var removable = CanRemove && RemoveCommand is not null;
		foreach (var tag in tags) {
			var chip = MakeChip(tag, removable);
			m_chips.Add(chip);
			Children.Add(chip);
		}

		Children.Add(m_overflow);

		var all = new WrapPanel { Orientation = Orientation.Horizontal, MaxWidth = 280, ItemSpacing = 4, LineSpacing = 4 };
		foreach (var tag in tags) all.Children.Add(MakeChip(tag, false, true));
		ToolTip.SetTip(this, all);
	}

	/**
	 * @brief Computes (and caches) the overflow pill's width from its dots and "+N" text, without building it
	 * @param count  Hidden tags
	 * @return Width in pixels, rounded up
	 */
	private double OverflowWidth(int count) {
		if (m_overflowWidths.TryGetValue(count, out var cached)) return cached;

		var dots = Math.Min(count, MaxOverflowDots);
		var dotsWidth = DotSize * dots + m_overflowDots.Spacing * (dots - 1);
		var typeface = new Typeface(m_overflowText.FontFamily, m_overflowText.FontStyle, m_overflowText.FontWeight);
		using var layout = new TextLayout($"+{count}", typeface, m_overflowText.FontSize, null);
		var padding = m_overflow.Padding.Left + m_overflow.Padding.Right;
		var width = padding + dotsWidth + 3 + layout.Width;
		return m_overflowWidths[count] = Math.Ceiling(width);
	}

	/**
	 * @brief Fills the overflow pill with the first hidden tags' dots and the count
	 * @param tags         All tags
	 * @param firstHidden  Index of the first hidden tag
	 */
	private void SetOverflow(IReadOnlyList<AssetTag> tags, int firstHidden) {
		var count = tags.Count - firstHidden;
		if (count == m_overflowCount) return;
		m_overflowCount = count;

		m_overflowDots.Children.Clear();
		for (var i = 0; i < Math.Min(count, MaxOverflowDots); i++)
			m_overflowDots.Children.Add(MakeDot(tags[firstHidden + i]));
		m_overflowText.Text = $"+{count}";
	}

	/**
	 * @brief Builds one tag pill
	 * @param tag The tag; name and color are bound, not copied
	 * @param removable Add the hover X that runs RemoveCommand
	 * @param large Tooltip size: bigger dot and 12 px text instead of 10
	 * @return The pill
	 */
	private Control MakeChip(AssetTag tag, bool removable, bool large = false) {
		var dot = MakeDot(tag, large);
		var cell = new Panel { Width = DotSize, Height = DotSize, VerticalAlignment = VerticalAlignment.Center };
		cell.Children.Add(dot);

		var label = MakeLabel(large);
		label[!TextBlock.TextProperty] = new Binding(nameof(AssetTag.Name)) { Source = tag };

		var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = large ? 4 : 3 };
		content.Children.Add(cell);
		content.Children.Add(label);
		var chip = MakePill(content, true);
		if (!removable) return chip;

		var remove = new Border {
			Margin = new Thickness(-1.5),
			IsVisible = false,
			Cursor = new Cursor(StandardCursorType.Hand),
			Background = Brushes.Transparent,
			Child = new LucideIcon {
				Kind = LucideIconKind.X,
				Size = 9,
				StrokeWidth = 3.5,
				Foreground = Resource("Text") ?? Brushes.White
			}
		};
		remove.Classes.Add(RemoveClass);
		ToolTip.SetTip(remove, "Remove tag");
		remove.PointerPressed += (_, e) => {
			if (!e.GetCurrentPoint(remove).Properties.IsLeftButtonPressed) return;
			e.Handled = true;
			var command = RemoveCommand;
			if (command?.CanExecute(tag) == true) command.Execute(tag);
		};
		cell.Children.Add(remove);

		chip.PointerEntered += (_, _) => {
			dot.IsVisible = false;
			remove.IsVisible = true;
		};
		chip.PointerExited += (_, _) => {
			dot.IsVisible = true;
			remove.IsVisible = false;
		};
		return chip;
	}

	/**
	 * @param tag    Tag whose Brush colors the dot
	 * @param large  Tooltip size
	 * @return A round dot
	 */
	private static Border MakeDot(AssetTag tag, bool large = false) {
		var dot = new Border {
			Width = large ? DotSize * 1.5f : DotSize,
			Height = large ? DotSize * 1.5f : DotSize,
			CornerRadius = new CornerRadius(100),
			VerticalAlignment = VerticalAlignment.Center
		};
		dot[!Border.BackgroundProperty] = new Binding(nameof(AssetTag.Brush)) { Source = tag };
		return dot;
	}

	/**
	 * @param large  Tooltip size
	 * @return A SemiBold TextMuted label, 10 px (12 px large)
	 */
	private static TextBlock MakeLabel(bool large = false) {
		return new TextBlock {
			FontSize = large ? 12 : 10,
			FontWeight = FontWeight.SemiBold,
			Foreground = Resource("TextMuted") ?? Brushes.Gray,
			VerticalAlignment = VerticalAlignment.Center
		};
	}

	/**
	 * @param content  Pill content
	 * @param large    More padding
	 * @return A fully rounded Bg4 border
	 */
	private static Border MakePill(Control content, bool large = false) {
		return new Border {
			Background = Resource("Bg4") ?? Brushes.DimGray,
			Padding = new Thickness(large ? 6 : 4, large ? 2 : 1),
			CornerRadius = new CornerRadius(100),
			Child = content
		};
	}

	/**
	 * @param key  Theme resource key
	 * @return The brush, or null if missing
	 */
	private static IBrush? Resource(string key) {
		if (Application.Current?.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) == true)
			return r as IBrush;
		return null;
	}
}
