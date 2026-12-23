/**
 * @file ToolControls.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Layout controls of the tool kit: colored text, headings, pages, row lists, stat strips and tabs
 * @ingroup editor_tools
 */

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;

namespace editor.Tools;

/**
 * @brief TextBlock colored by a Level
 *
 * It sets one of the style classes `muted`, `good`, `warn`, `bad`, `info` or
 * `accent`, which `Resources/ToolStyles.axaml` colors. Use it in tool XAML
 * wherever a number should turn yellow or red past a threshold.
 *
 * @ingroup editor_tools
 */
public class LevelText : TextBlock {
	public static readonly StyledProperty<Level> LevelProperty = AvaloniaProperty.Register<LevelText, Level>(nameof(Level));

	public Level Level { get => GetValue(LevelProperty); set => SetValue(LevelProperty, value); }

	protected override Type StyleKeyOverride => typeof(TextBlock);

	/**
	 * @brief Reapplies the classes when Level changes
	 * @param change  Property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == LevelProperty) ApplyLevel(Classes, Level);
	}

	/**
	 * @brief Sets exactly one level class (or none) on a class list, table cells reuse it
	 * @param classes  Classes to edit
	 * @param level    Level to show
	 */
	internal static void ApplyLevel(Classes classes, Level level) {
		classes.Set("muted", level == Level.Muted);
		classes.Set("good", level == Level.Good);
		classes.Set("warn", level == Level.Warn);
		classes.Set("bad", level == Level.Bad);
		classes.Set("info", level == Level.Info);
		classes.Set("accent", level == Level.Accent);
	}
}

/**
 * @brief Small bold title over the rows that follow it
 * @ingroup editor_tools
 */
public sealed class Heading : TextBlock {
	protected override Type StyleKeyOverride => typeof(Heading);
}

/**
 * @brief Content of one tab: a scrolling vertical stack with even gaps between children
 * @ingroup editor_tools
 */
public sealed class Page : ItemsControl {
	public static readonly StyledProperty<double> SpacingProperty = AvaloniaProperty.Register<Page, double>(nameof(Spacing), 4);

	public double Spacing { get => GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

	protected override Type StyleKeyOverride => typeof(Page);
}

/**
 * @brief Vertical list of Row, Verdict or settings items whose label columns line up
 *
 * It's a shared-size scope, so every label in it gets the width of the widest one.
 *
 * @ingroup editor_tools
 */
public sealed class Rows : ItemsControl {
	public Rows() {
		Grid.SetIsSharedSizeScope(this, true);
	}

	protected override Type StyleKeyOverride => typeof(Rows);
}

/**
 * @brief Summary numbers side by side, wrapping onto more lines when the panel narrows
 * @ingroup editor_tools
 */
public sealed class Stats : ItemsControl {
	public static readonly StyledProperty<double> ItemWidthProperty = AvaloniaProperty.Register<Stats, double>(nameof(ItemWidth), 58);

	public double ItemWidth { get => GetValue(ItemWidthProperty); set => SetValue(ItemWidthProperty, value); }

	protected override Type StyleKeyOverride => typeof(Stats);

	/**
	 * @brief Applies ItemWidth to each item container
	 * @param container  Item container
	 * @param item       Item
	 * @param index      Item index
	 */
	protected override void PrepareContainerForItemOverride(Control container, object? item, int index) {
		base.PrepareContainerForItemOverride(container, item, index);
		container.MinWidth = ItemWidth;
	}
}

/**
 * @brief Tab strip of a tool; when the panel is narrower than its tabs the strip scrolls sideways, also with a vertical wheel
 *
 * Bind SelectedIndex to ToolViewModel.SelectedTab so the view model knows
 * which tab to refresh.
 *
 * @ingroup editor_tools
 */
public sealed class ToolTabs : TabControl {
	private ScrollViewer? m_strip;

	protected override Type StyleKeyOverride => typeof(ToolTabs);

	/**
	 * @brief Finds the header strip in the new template and hooks wheel and scroll events on it
	 * @param e  Template args
	 */
	protected override void OnApplyTemplate(TemplateAppliedEventArgs e) {
		base.OnApplyTemplate(e);
		if (m_strip is not null) m_strip.ScrollChanged -= OnStripScrolled;
		m_strip = e.NameScope.Find<ScrollViewer>("PART_HeaderScroll");
		if (m_strip is not null) {
			m_strip.AddHandler(PointerWheelChangedEvent, OnStripWheel, handledEventsToo: true);
			m_strip.ScrollChanged += OnStripScrolled;
		}

		UpdateCorner();
	}

	/**
	 * @brief On a tab change, updates the corner shape and scrolls the picked tab fully into view
	 * @param change  Property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property != SelectedIndexProperty) return;
		UpdateCorner();
		// a tab picked at the edge of the strip slides fully into view
		Dispatcher.UIThread.Post(() => ContainerFromIndex(SelectedIndex)?.BringIntoView(), DispatcherPriority.Loaded);
	}

	/**
	 * @brief Keeps the corner shape right while the strip scrolls
	 * @param sender  Strip
	 * @param e       Unused
	 */
	private void OnStripScrolled(object? sender, ScrollChangedEventArgs e) => UpdateCorner();

	private void UpdateCorner() => Classes.Set("first", SelectedIndex == 0 && (m_strip is null || m_strip.Offset.X < 0.5));

	/**
	 * @brief Scrolls the strip sideways by 48 px per wheel notch, using whichever wheel axis moved more
	 * @param sender  Strip
	 * @param e       Wheel event; marked handled when the strip can scroll
	 */
	private static void OnStripWheel(object? sender, PointerWheelEventArgs e) {
		if (sender is not ScrollViewer strip || strip.Extent.Width <= strip.Viewport.Width) return;
		var delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
		strip.Offset = strip.Offset.WithX(Math.Clamp(strip.Offset.X - (delta * 48), 0, strip.Extent.Width - strip.Viewport.Width));
		e.Handled = true;
	}
}
