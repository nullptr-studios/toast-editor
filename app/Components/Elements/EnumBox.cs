/**
 * @file EnumBox.cs
 * @author Xein
 * @date 28 Jun 2026
 * @brief Dropdown for picking one string from a list, with search, optional groups and keyboard navigation
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace editor.Components.Elements;

/**
 * @brief The editor's replacement for ComboBox: a field showing Value plus a chevron, opening a popup list of Options
 *
 * Why not ComboBox: this one handles thousands of options (only MaxShown = 150 render; a "N more,
 * type to search" line follows), shows a search box once there are more than SearchThreshold = 12
 * options, filters with FuzzyMatcher, and can group options under foldable headers.
 *
 * Template parts (Resources/EnumBox.axaml): PART_Root (tap to open), PART_Popup (light-dismiss,
 * at least as wide as the field), PART_Search, PART_List (inside a ScrollViewer capped at 320 px).
 *
 * Keyboard, while the search box has focus: Up/Down move the highlight, Enter picks, Escape closes.
 * Without a search box (12 or fewer options) there's no keyboard navigation; it's click only.
 *
 * Groups maps option to group name. Options with no entry land in "Other". When the popup opens,
 * every group is folded except the first group and the one holding the current value; typing a
 * search unfolds everything. Grouped lists don't apply the MaxShown cap.
 *
 * The selected option is drawn Red with Bg1 text and the highlight is Bg4.
 *
 * @code{.xml}
 * <elements:EnumBox Classes="compact-field"
 *                   Value="{Binding StringVal, Mode=TwoWay}"
 *                   Options="{Binding EnumOptions}" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class EnumBox : TemplatedControl {
	public static readonly StyledProperty<string?> ValueProperty =
		AvaloniaProperty.Register<EnumBox, string?>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<IEnumerable<string>?> OptionsProperty =
		AvaloniaProperty.Register<EnumBox, IEnumerable<string>?>(nameof(Options));

	public static readonly DirectProperty<EnumBox, bool> IsOpenProperty =
		AvaloniaProperty.RegisterDirect<EnumBox, bool>(nameof(IsOpen), o => o.m_isOpen);

	public static readonly StyledProperty<IReadOnlyDictionary<string, string>?> GroupsProperty =
		AvaloniaProperty.Register<EnumBox, IReadOnlyDictionary<string, string>?>(nameof(Groups));

	public const int SearchThreshold = 12;

	/**
	 * @brief List row for a group header
	 * @param Text Group name
	 * @param Folded Whether the group's options are hidden
	 * @param Count Matching options in the group
	 * @return The row (doxygen reads positional records as functions)
	 */
	private sealed record Header(string Text, bool Folded, int Count);

	/**
	 * @brief List row saying how many options were cut by MaxShown
	 * @param Count Options not shown
	 * @return The row (doxygen reads positional records as functions)
	 */
	private sealed record More(int Count);

	public const int MaxShown = 150;

	private readonly HashSet<string> m_folded = [];

	private bool m_isOpen;
	private ItemsControl? m_list;
	private TextBox? m_search;
	private List<string> m_visible = [];
	private int m_highlight = -1;
	private Button? m_highlighted;

	private Popup? m_popup;

	public string? Value {
		get => GetValue(ValueProperty);
		set => SetValue(ValueProperty, value);
	}

	public IEnumerable<string>? Options {
		get => GetValue(OptionsProperty);
		set => SetValue(OptionsProperty, value);
	}

	public IReadOnlyDictionary<string, string>? Groups {
		get => GetValue(GroupsProperty);
		set => SetValue(GroupsProperty, value);
	}

	public bool IsOpen {
		get => m_isOpen;
		private set => SetAndRaise(IsOpenProperty, ref m_isOpen, value);
	}

	protected override Type StyleKeyOverride => typeof(EnumBox);

	/**
	 * @brief Hooks up the template parts and sets the list's item template
	 * @param e  Template arguments
	 */
	protected override void OnApplyTemplate(TemplateAppliedEventArgs e) {
		base.OnApplyTemplate(e);

		if (m_popup is not null) m_popup.Closed -= OnPopupClosed;

		m_popup = e.NameScope.Find<Popup>("PART_Popup");
		m_list = e.NameScope.Find<ItemsControl>("PART_List");
		var root = e.NameScope.Find<Control>("PART_Root");

		if (root is not null) root.Tapped += OnRootTapped;
		if (m_popup is not null) m_popup.Closed += OnPopupClosed;
		if (m_search is not null) {
			m_search.TextChanged -= OnSearchChanged;
			m_search.KeyDown -= OnSearchKey;
		}
		m_search = e.NameScope.Find<TextBox>("PART_Search");
		if (m_search is not null) {
			m_search.TextChanged += OnSearchChanged;
			m_search.KeyDown += OnSearchKey;
		}
		if (m_list is not null) {
			m_list.ItemTemplate = new FuncDataTemplate<object>((item, _) => item switch {
				Header header => BuildHeader(header),
				More more => BuildMore(more),
				_ => BuildOption((string)item)
			});
			Rebuild();
		}

	}

	/**
	 * @brief Rebuilds the list when Options or Groups change
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if ((change.Property == OptionsProperty || change.Property == GroupsProperty) && m_list is not null) Rebuild();
	}

	/**
	 * @brief Toggles the popup unless disabled
	 * @param sender  PART_Root
	 * @param e       Tap arguments
	 */
	private void OnRootTapped(object? sender, TappedEventArgs e) {
		if (!IsEnabled) return;
		ToggleOpen();
		e.Handled = true;
	}

	/**
	 * @brief Keeps IsOpen in sync when the popup light-dismisses
	 * @param sender  The popup
	 * @param e       Unused
	 */
	private void OnPopupClosed(object? sender, EventArgs e) {
		IsOpen = false;
	}

	private void ToggleOpen() {
		IsOpen = !IsOpen;
		if (m_popup is not null) m_popup.IsOpen = IsOpen;
		if (!IsOpen) return;
		// Fresh state on every open: empty search, shown only for long lists.
		if (m_search is not null) {
			m_search.Text = "";
			m_search.IsVisible = (Options?.Count() ?? 0) > SearchThreshold;
		}
		// Fold every group except the first and the one with the current value, so a long grouped
		// list opens short but the selection is still visible.
		m_folded.Clear();
		if (Groups is { } groupNames) {
			var first = groupNames.Values.FirstOrDefault();
			var current = Value is { } value && groupNames.TryGetValue(value, out var own) ? own : null;
			foreach (var name in groupNames.Values.Distinct())
				if (name != first && name != current) m_folded.Add(name);
		}
		// Focus is posted because the popup's visual tree doesn't exist until the next layout pass.
		Rebuild(highlightValue: true);
		if (m_search is { IsVisible: true }) Dispatcher.UIThread.Post(() => m_search.Focus());
	}

	/**
	 * @brief Refilters as the search text changes
	 * @param sender  PART_Search
	 * @param e       Unused
	 */
	private void OnSearchChanged(object? sender, TextChangedEventArgs e) => Rebuild();

	/**
	 * @brief Up/Down/Enter/Escape handling in the search box
	 * @param sender  PART_Search
	 * @param e       Key arguments
	 */
	private void OnSearchKey(object? sender, KeyEventArgs e) {
		switch (e.Key) {
			case Key.Down:
				m_highlight = Math.Min(m_highlight + 1, m_visible.Count - 1);
				Rebuild(keepHighlight: true);
				break;
			case Key.Up:
				m_highlight = Math.Max(m_highlight - 1, 0);
				Rebuild(keepHighlight: true);
				break;
			case Key.Enter:
				if (m_highlight >= 0 && m_highlight < m_visible.Count) Select(m_visible[m_highlight]);
				break;
			case Key.Escape:
				IsOpen = false;
				if (m_popup is not null) m_popup.IsOpen = false;
				break;
			default:
				return;
		}
		e.Handled = true;
	}

	/**
	 * @brief Refilters Options and rebuilds the list rows
	 *
	 * The item template builds new buttons each time, so this is how the highlight and selection
	 * colors get redrawn too.
	 * @param highlightValue Put the highlight on the current Value (used when opening)
	 * @param keepHighlight Leave m_highlight alone (used by arrow keys and folding)
	 */
	private void Rebuild(bool highlightValue = false, bool keepHighlight = false) {
		if (m_list is null) return;
		// Filter first; grouping and the cap work on the matching options only.
		var all = Options?.ToList() ?? [];
		var query = m_search?.Text?.Trim() ?? "";
		var matching = all.Where(o => query.Length == 0 || FuzzyMatcher.Matches(o, query)).ToList();
		var items = new List<object>();
		// Three shapes of list:
		// - grouped: a Header per group (in first-seen order), its options unless folded; folding is
		//   ignored while searching so matches are never hidden. No cap.
		// - long flat: first MaxShown matches plus a More row, with the current value pushed to the
		//   top if it was cut so the selection is always reachable.
		// - short flat: everything.
		if (Groups is { } groups) {
			var searching = query.Length > 0;
			foreach (var group in matching.GroupBy(o => groups.GetValueOrDefault(o, "Other"))) {
				var folded = !searching && m_folded.Contains(group.Key);
				items.Add(new Header(group.Key, folded, group.Count()));
				if (!folded) items.AddRange(group);
			}
			m_visible = items.OfType<string>().ToList();
		} else if (matching.Count > MaxShown) {
			m_visible = matching.Take(MaxShown).ToList();
			if (Value is { } current && !m_visible.Contains(current) && matching.Contains(current)) m_visible.Insert(0, current);
			items.AddRange(m_visible);
			items.Add(new More(matching.Count - m_visible.Count));
		} else {
			m_visible = matching;
			items.AddRange(matching);
		}
		// Highlight the current value when asked and present, else the first row, else nothing.
		// The scroll is posted at Loaded priority so the new buttons exist before BringIntoView.
		if (!keepHighlight) m_highlight = highlightValue && Value is { } v && m_visible.IndexOf(v) is var at and >= 0 ? at : m_visible.Count > 0 ? 0 : -1;
		m_highlighted = null;
		m_list.ItemsSource = items;
		Dispatcher.UIThread.Post(() => m_highlighted?.BringIntoView(), DispatcherPriority.Loaded);
	}

	/**
	 * @brief Builds a Bg4 group header button that toggles the fold
	 * @param header  Row data
	 * @return The button
	 */
	private Control BuildHeader(Header header) {
		var line = new Button {
			Content = new TextBlock {
				Text = (header.Folded ? "▸  " : "▾  ") + header.Text + "   " + header.Count,
				FontSize = 13,
				FontWeight = FontWeight.Bold,
				Foreground = Brush("Text")
			},
			HorizontalAlignment = HorizontalAlignment.Stretch,
			HorizontalContentAlignment = HorizontalAlignment.Left,
			Background = Brush("Bg4"),
			BorderThickness = new Thickness(0),
			Padding = new Thickness(8, 5),
			Margin = new Thickness(0, 4, 0, 0),
			CornerRadius = new CornerRadius(4),
			Cursor = new Cursor(StandardCursorType.Hand)
		};
		line.Click += (_, _) => {
			if (!m_folded.Remove(header.Text)) m_folded.Add(header.Text);
			Rebuild(keepHighlight: true);
		};
		return line;
	}

	/**
	 * @brief Builds the muted "N more, type to search" line
	 * @param more  Row data
	 * @return The text block
	 */
	private static Control BuildMore(More more) {
		return new TextBlock {
			Text = $"{more.Count} more, type to search",
			FontSize = 12,
			Foreground = Brush("TextMuted"),
			Margin = new Thickness(8, 4)
		};
	}

	/**
	 * @brief Sets Value and closes the popup
	 * @param option  The picked option
	 */
	private void Select(string option) {
		Value = option;
		IsOpen = false;
		if (m_popup is not null) m_popup.IsOpen = false;
	}

	/**
	 * @brief Builds an option button: Red when selected, Bg4 when highlighted
	 * @param option  Option text
	 * @return The button
	 */
	private Control BuildOption(string option) {
		var selected = string.Equals(option, Value, StringComparison.Ordinal);
		var highlighted = m_highlight >= 0 && m_highlight < m_visible.Count && m_visible[m_highlight] == option;
		var btn = new Button {
			Content = new TextBlock { Text = option },
			HorizontalAlignment = HorizontalAlignment.Stretch,
			HorizontalContentAlignment = HorizontalAlignment.Left,
			Background = selected ? Brush("Red") : highlighted ? Brush("Bg4") : Brushes.Transparent,
			Foreground = Brush(selected ? "Bg1" : "Text"),
			BorderThickness = new Thickness(0),
			Padding = new Thickness(8, 6),
			CornerRadius = new CornerRadius(4),
			Cursor = new Cursor(StandardCursorType.Hand),
			FontSize = 15
		};
		btn.Click += (_, _) => Select(option);
		if (highlighted) m_highlighted = btn;
		return btn;
	}

	/**
	 * @param key  Theme resource key
	 * @return The brush, or null if missing
	 */
	private static IBrush? Brush(string key) {
		if (Application.Current?.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) == true)
			return r as IBrush;
		return null;
	}
}
