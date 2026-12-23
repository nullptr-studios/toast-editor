/**
 * @file LogsView.axaml.cs
 * @author Xein
 * @date 09 Jun 2026
 * @brief The Logs panel view: toolbar, severity toggles, filter flyout and the log table
 * @ingroup editor_logs
 */

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace editor.Logger;

/**
 * @brief Code-behind of the Logs dock panel; handles scrolling, search keys and double-click
 *
 * The list is drawn newest-first (see ReverseLogList), so "follow the latest"
 * means staying at scroll offset 0. Scrolling down (away from the top) turns
 * auto-scroll off; scrolling back to the top turns it on again.
 *
 * @see @ref editor_logs
 * @ingroup editor_logs
 */
public partial class LogsView : UserControl {
	private const double RowFontSize = 13;

	public LogsView() {
		InitializeComponent();
	}

	/**
	 * @brief Starts the log connection the first time the panel is shown, and measures the font for column widths
	 * @param e  Attachment args
	 */
	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
		base.OnAttachedToVisualTree(e);
		if (DataContext is LogsViewModel vm) {
			vm.Start();
			vm.ScrollToNewestRequested += OnScrollToNewest;
			vm.SetGlyphAdvance(MeasureGlyphAdvance());
		}
	}

	/**
	 * @brief Unhooks scrolling; the connection keeps running, so logs still collect while the panel is hidden
	 * @param e  Detachment args
	 */
	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
		base.OnDetachedFromVisualTree(e);
		if (DataContext is LogsViewModel vm) vm.ScrollToNewestRequested -= OnScrollToNewest;
	}

	/**
	 * @brief Measures one character of the row font (FiraCode Nerd Font, then Consolas, then monospace)
	 * @return Advance width in pixels
	 */
	private static double MeasureGlyphAdvance() {
		var typeface = new Typeface(new FontFamily("FiraCode Nerd Font,Consolas,monospace"));
		var formatted = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
			typeface, RowFontSize, Brushes.White);
		return formatted.Width;
	}

	private void OnScrollToNewest() {
		Dispatcher.UIThread.Post(() => {
			if (DataContext is LogsViewModel { AutoScroll: true } && LogList.Scroll is { } scroll)
				scroll.Offset = scroll.Offset.WithY(0);
		}, DispatcherPriority.Background);
	}

	/**
	 * @brief Turns auto-scroll off on a wheel-down, and back on when a wheel-up reaches the top
	 *
	 * The top check is posted so it runs after the ListBox has applied the scroll.
	 * Dragging the scrollbar doesn't go through here, so it doesn't change auto-scroll.
	 *
	 * @param sender  The list
	 * @param e       Wheel event
	 */
	private void OnListPointerWheelChanged(object? sender, PointerWheelEventArgs e) {
		if (DataContext is not LogsViewModel vm) return;

		if (e.Delta.Y < 0) {
			vm.OnUserScrolled(false);
			return;
		}

		Dispatcher.UIThread.Post(() => {
			var isAtTop = LogList.Scroll is not { } scroll || scroll.Offset.Y <= 0;
			if (isAtTop) vm.OnUserScrolled(true);
		}, DispatcherPriority.Input);
	}

	/**
	 * @brief Escape clears the search (or leaves the box if it's empty); Enter leaves the box
	 * @param sender  Search box
	 * @param e       Key event
	 */
	private void OnSearchKeyDown(object? sender, KeyEventArgs e) {
		if (DataContext is not LogsViewModel vm) return;

		if (e.Key == Key.Escape) {
			e.Handled = true;
			if (string.IsNullOrEmpty(vm.SearchText)) TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
			else vm.SearchText = "";
		} else if (e.Key == Key.Enter) {
			e.Handled = true;
			TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
		}
	}

	/**
	 * @brief Double-click on a row opens its LogDetailWindow
	 * @param sender  Row control; its DataContext is the LogEntry
	 * @param e       Unused
	 */
	private void OnRowDoubleTapped(object? sender, TappedEventArgs e) {
		if (sender is Control { DataContext: LogEntry entry } && DataContext is LogsViewModel vm)
			vm.OpenEntryCommand.Execute(entry);
	}
}
