/**
 * @file LogDetailWindow.axaml.cs
 * @author Xein
 * @date 28 Jul 2026
 * @brief Pop-up window showing one log entry in full
 * @ingroup editor_logs
 */

using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace editor.Logger;

/**
 * @brief Detail view for a log line: full message, details, file:line, sink, timestamp and backtrace
 *
 * Opened by double-clicking a row or "Open" in its context menu. It's a
 * normal (non-modal) window, so you can keep several open side by side.
 * The table cuts messages at `editor.logs.max_message_length`; this window
 * always shows the whole thing.
 *
 * @ingroup editor_logs
 */
public partial class LogDetailWindow : Window {
	public LogDetailWindow() {
		InitializeComponent();
	}

	/**
	 * @brief Shows an entry
	 * @param entry  Entry to display; becomes the DataContext
	 */
	public LogDetailWindow(LogEntry entry) : this() {
		DataContext = entry;
	}

	private LogEntry? Entry => DataContext as LogEntry;

	/**
	 * @brief Copy button: the entry as a CSV line
	 * @param sender  Button
	 * @param e       Unused
	 */
	private async void OnCopy(object? sender, RoutedEventArgs e) {
		if (Entry is { } entry && Clipboard is { } clipboard)
			await clipboard.SetTextAsync(LogCsv.ToCsvLine(entry));
	}

	/**
	 * @brief Copy message button: only the untrimmed message
	 * @param sender  Button
	 * @param e       Unused
	 */
	private async void OnCopyMessage(object? sender, RoutedEventArgs e) {
		if (Entry is { } entry && Clipboard is { } clipboard)
			await clipboard.SetTextAsync(entry.Message);
	}

	/**
	 * @brief Copy backtrace button
	 * @param sender  Button
	 * @param e       Unused
	 */
	private async void OnCopyBacktrace(object? sender, RoutedEventArgs e) {
		if (Entry is { } entry && Clipboard is { } clipboard)
			await clipboard.SetTextAsync(entry.Backtrace);
	}

	/**
	 * @brief Close button
	 * @param sender  Button
	 * @param e       Unused
	 */
	private void OnClose(object? sender, RoutedEventArgs e) {
		Close();
	}
}
