/**
 * @file LogsViewModel.cs
 * @author Xein
 * @date 14 May 2026
 * @brief State and filtering of the Logs dock panel
 * @ingroup editor_logs
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using editor.Components.Modals;
using Lucide.Avalonia;

namespace editor.Logger;

/**
 * @brief The Logs panel: receives every engine and editor log line, counts them and filters what's shown
 *
 * Data flow: LogClient decodes batches on a network thread and calls
 * HandleNewLogs(), which only appends to a locked pending buffer and posts
 * one Flush() to the UI thread. Flush() moves the buffer into m_all (the
 * complete history), bumps the counters, creates sink rows for new sinks and
 * rebuilds the visible list. Bursts of thousands of lines cost one rebuild
 * per UI pass instead of one per line.
 *
 * A line is shown when all three filters pass: its global severity toggle,
 * its sink's toggle for that severity (errors can't be hidden per sink), and
 * every whitespace-separated search token appearing somewhere in its
 * severity, sink, file:line, message or details (case-insensitive, AND).
 * Search is debounced by 250 ms. Critical lines count and filter as errors.
 *
 * Toggle states are saved per project through LogFilterState. The defaults
 * are ERROR, WARN and INFO on, TRACE off. Timestamps are hidden by default.
 *
 * Nothing caps m_all. A long session with chatty trace logging grows the
 * editor's memory until you press Clear, and every filter change scans the
 * whole history.
 *
 * @mainthread except HandleNewLogs(), which is called from the network thread.
 * @see @ref editor_logs
 * @ingroup editor_logs
 */
public partial class LogsViewModel : Tool {
	private const string SeverityKeyTrace = "trace";
	private const string SeverityKeyInfo = "info";
	private const string SeverityKeyWarning = "warning";
	private const string SeverityKeyError = "error";

	private const int SearchDebounceMs = 250;

	private const int FlushIntervalMs = 100;

	private const int MaxSeverityLabelLen = 5;
	private const int TimestampLabelLen = 15;
	private const double SeverityBarAndGapPx = 8; // 4px color bar + 4px spacing before the label
	private const double ColumnPaddingPx = 20;

	private readonly List<LogEntry> m_all = [];

	private readonly LogClient m_client;
	private readonly LogFilterState m_filterState = LogFilterState.Load();
	private readonly List<LogEntry> m_pendingBuffer = [];

	private readonly object m_pendingLock = new();

	private readonly SeverityFilterViewModel[] m_severityByBucket;
	private readonly long[] m_severityCounts = new long[4];
	private readonly bool[] m_severityEnabled = new bool[4];
	private readonly Dictionary<string, SinkFilterViewModel> m_sinksByName = new(StringComparer.Ordinal);

	[ObservableProperty] private bool m_autoScroll = true;
	[ObservableProperty] private double m_fileColumnWidth;
	private bool m_flushQueued;

	private double m_glyphAdvance = 8;
	private int m_maxFileLen = 8;
	private int m_maxSinkLen = 4;
	[ObservableProperty] private int m_rowCount;

	[ObservableProperty] private IReadOnlyList<ScrollMarker> m_scrollMarkers = [];
	private CancellationTokenSource? m_searchDebounceCts;
	[ObservableProperty] private string m_searchText = "";

	private string[] m_searchTokens = [];

	[ObservableProperty] private double m_severityColumnWidth;
	[ObservableProperty] private bool m_showTimestamps; // off by default
	[ObservableProperty] private double m_sinkColumnWidth;
	private bool m_started;
	private bool m_suppressSinkRebuild;
	[ObservableProperty] private double m_timestampColumnWidth;

	public LogsViewModel() {
		m_client = new LogClient();
		m_client.OnLogReceived += HandleNewLogs;

		var error = new SeverityFilterViewModel {
			Label = "ERROR", Severity = 3, Icon = LucideIconKind.OctagonX,
			IsEnabled = m_filterState.GetSeverity(SeverityKeyError, true)
		};
		var warning = new SeverityFilterViewModel {
			Label = "WARN", Severity = 2, Icon = LucideIconKind.TriangleAlert,
			IsEnabled = m_filterState.GetSeverity(SeverityKeyWarning, true)
		};
		var info = new SeverityFilterViewModel {
			Label = "INFO", Severity = 1, Icon = LucideIconKind.Info,
			IsEnabled = m_filterState.GetSeverity(SeverityKeyInfo, true)
		};
		var trace = new SeverityFilterViewModel {
			Label = "TRACE", Severity = 0, Icon = LucideIconKind.MessageSquare,
			IsEnabled = m_filterState.GetSeverity(SeverityKeyTrace, false) // default to off for trace
		};

		m_severityByBucket = [trace, info, warning, error];
		foreach (var s in m_severityByBucket) {
			m_severityEnabled[s.Severity] = s.IsEnabled;
			s.OnToggled = OnSeverityToggled;
			s.BumpCount(0);
		}

		Severities = [error, warning, info, trace];

		RecomputeColumnWidths();
	}

	public ReverseLogList Rows { get; } = new();
	public ObservableCollection<SeverityFilterViewModel> Severities { get; }
	public ObservableCollection<SinkFilterViewModel> Sinks { get; } = [];

	public event Action? ScrollToNewestRequested;

	public void Start() {
		if (m_started) return;
		m_started = true;
		m_client.start();
	}

	public void Stop() {
		if (!m_started) return;
		m_started = false;
		m_client.stop();
	}

	/**
	 * @brief Turns auto-scroll on at the top of the list and off anywhere else
	 * @param isAtTop  Whether the list is scrolled to the newest line
	 */
	public void OnUserScrolled(bool isAtTop) {
		if (isAtTop) {
			if (!AutoScroll) AutoScroll = true;
		} else {
			if (AutoScroll) AutoScroll = false;
		}
	}

	/**
	 * @brief Sets the measured character width and resizes the columns
	 * @param advance  Pixels per character; ignored if not positive
	 */
	public void SetGlyphAdvance(double advance) {
		if (advance <= 0) return;
		m_glyphAdvance = advance;
		RecomputeColumnWidths();
	}

	/**
	 * @brief Jumps to the newest line when auto-scroll is switched on
	 * @param value  New state
	 */
	partial void OnAutoScrollChanged(bool value) {
		if (value) ScrollToNewestRequested?.Invoke();
	}

	/**
	 * @brief Splits the search into tokens and schedules a debounced rebuild, canceling the previous one
	 * @param value  New search text
	 */
	partial void OnSearchTextChanged(string value) {
		m_searchTokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

		m_searchDebounceCts?.Cancel();
		var cts = new CancellationTokenSource();
		m_searchDebounceCts = cts;
		_ = DebouncedRebuildAsync(cts.Token);
	}

	[RelayCommand]
	private void ClearLogs() {
		m_all.Clear();
		Array.Clear(m_severityCounts);
		foreach (var s in m_severityByBucket) s.BumpCount(0);
		Rows.ResetTo([]);
	}

	/**
	 * @brief `OpenEntryCommand`: double-click or "Open", shows a LogDetailWindow owned by the active window
	 * @param entry  Row to open
	 */
	[RelayCommand]
	private void OpenEntry(LogEntry? entry) {
		if (entry is null) return;
		var window = new LogDetailWindow(entry);
		var owner = ModalService.FindActiveWindow();
		if (owner is not null) window.Show(owner);
		else window.Show();
	}

	/**
	 * @brief `CopyEntryCommand`: "Copy" in the row menu, copies the row as a CSV line
	 * @param entry  Row
	 * @return Task that finishes when the clipboard is set
	 */
	[RelayCommand]
	private async Task CopyEntry(LogEntry? entry) {
		if (entry is null) return;
		await CopyToClipboardAsync(LogCsv.ToCsvLine(entry));
	}

	/**
	 * @brief `CopyEntryMessageCommand`: "Copy message" in the row menu, copies the full message
	 * @param entry  Row
	 * @return Task that finishes when the clipboard is set
	 */
	[RelayCommand]
	private async Task CopyEntryMessage(LogEntry? entry) {
		if (entry is null) return;
		await CopyToClipboardAsync(entry.Message);
	}

	[RelayCommand]
	private void ResetSinkFilters() {
		m_suppressSinkRebuild = true;
		try {
			foreach (var sink in m_sinksByName.Values)
			foreach (var s in sink.SeverityByBucket)
				if (!s.IsLocked)
					s.IsEnabled = true;
		} finally {
			m_suppressSinkRebuild = false;
		}

		m_filterState.ResetAllSinkSeverities();
		RebuildRows();
	}

	/**
	 * @brief `ToggleSinkQuickCommand`: the tri-state box on a sink row; switches WARN, INFO and TRACE together
	 *
	 * All on goes to all off; mixed or all off goes to all on.
	 *
	 * @param sink  Sink row
	 */
	[RelayCommand]
	private void ToggleSinkQuick(SinkFilterViewModel? sink) {
		if (sink is null) return;
		var next = sink.QuickToggleState != true;

		m_suppressSinkRebuild = true;
		try {
			sink.SeverityByBucket[0].IsEnabled = next;
			sink.SeverityByBucket[1].IsEnabled = next;
			sink.SeverityByBucket[2].IsEnabled = next;
		} finally {
			m_suppressSinkRebuild = false;
		}

		m_filterState.SetSinkSeverities(sink.Name, [
			(SeverityKeyFor(0), next),
			(SeverityKeyFor(1), next),
			(SeverityKeyFor(2), next)
		]);
		RebuildRows();
	}

	/**
	 * @brief Puts text on the clipboard of the active window, does nothing if there's no window
	 * @param text  Text to copy
	 * @return Task that finishes when the clipboard is set
	 */
	private static async Task CopyToClipboardAsync(string text) {
		if (ModalService.FindActiveWindow()?.Clipboard is { } clipboard)
			await clipboard.SetTextAsync(text);
	}

	/**
	 * @brief Waits SearchDebounceMs, then rebuilds unless a newer keystroke canceled it
	 * @param token  Canceled by the next search change
	 * @return Task that finishes after the rebuild or the cancel
	 */
	private async Task DebouncedRebuildAsync(CancellationToken token) {
		try {
			await Task.Delay(SearchDebounceMs, token);
		} catch (TaskCanceledException) {
			return;
		}

		if (token.IsCancellationRequested) return;
		RebuildRows();
	}

	/**
	 * @brief Receives a batch from the network thread and makes sure one Flush() is queued
	 *
	 * Holds m_pendingLock only to append and flip the flag, so the network
	 * thread never waits on UI work.
	 *
	 * @param newLogs  Decoded batch; ownership passes to the panel
	 * @threadsafe
	 */
	private void HandleNewLogs(List<LogEntry> newLogs) {
		// Coalescing: only the first batch after an idle period posts a Flush.
		// Later batches see m_flushQueued and just append; the queued Flush
		// picks them up.
		bool needsPost;
		lock (m_pendingLock) {
			m_pendingBuffer.AddRange(newLogs);
			needsPost = !m_flushQueued;
			m_flushQueued = true;
		}

		if (needsPost) Dispatcher.UIThread.Post(Flush, DispatcherPriority.Background);
	}

	private void Flush() {
		// Swap the buffer out under the lock, then do the slow work without it.
		List<LogEntry> drained;
		lock (m_pendingLock) {
			drained = [.. m_pendingBuffer];
			m_pendingBuffer.Clear();
		}

		if (drained.Count > 0) {
			m_all.AddRange(drained);
			UpdateColumnWidths(drained);

			foreach (var entry in drained) {
				var bucket = SeverityBucket(entry.Severity);
				m_severityByBucket[bucket].BumpCount(++m_severityCounts[bucket]);

				if (!m_sinksByName.TryGetValue(entry.Sink, out var sinkVm))
					sinkVm = AddSink(entry.Sink);
				sinkVm.BumpCount(bucket);
			}

			RebuildRows();
		}

		// Batches that arrived while we were rebuilding: post another Flush
		// a little later rather than loop here, so input and rendering get a turn in between.
		// Clearing m_flushQueued under the same lock as the check closes the
		// race with HandleNewLogs (a batch can't slip in unflushed).
		lock (m_pendingLock) {
			if (m_pendingBuffer.Count > 0)
				DispatcherTimer.RunOnce(Flush, TimeSpan.FromMilliseconds(FlushIntervalMs), DispatcherPriority.Background);
			else m_flushQueued = false;
		}
	}

	/**
	 * @brief Widens the sink and file columns if the batch has longer text than seen so far
	 * @param batch  New entries
	 */
	private void UpdateColumnWidths(IReadOnlyList<LogEntry> batch) {
		var changed = false;
		foreach (var e in batch) {
			if (e.Sink.Length > m_maxSinkLen) {
				m_maxSinkLen = e.Sink.Length;
				changed = true;
			}

			if (e.DisplayFileLine.Length > m_maxFileLen) {
				m_maxFileLen = e.DisplayFileLine.Length;
				changed = true;
			}
		}

		if (changed) RecomputeColumnWidths();
	}

	private void RecomputeColumnWidths() {
		SeverityColumnWidth = SeverityBarAndGapPx + MaxSeverityLabelLen * m_glyphAdvance + ColumnPaddingPx;
		SinkColumnWidth = m_maxSinkLen * m_glyphAdvance + ColumnPaddingPx;
		FileColumnWidth = m_maxFileLen * m_glyphAdvance + ColumnPaddingPx;
		TimestampColumnWidth = TimestampLabelLen * m_glyphAdvance + ColumnPaddingPx;
	}

	/**
	 * @brief Creates the filter row for a sink seen for the first time and inserts it in name order
	 *
	 * Its toggles start from the saved per-sink state. ERROR is locked on.
	 *
	 * @param sinkName  Sink name
	 * @return The new row
	 */
	private SinkFilterViewModel AddSink(string sinkName) {
		SeverityFilterViewModel MakeSeverity(string label, uint severity, LucideIconKind icon, bool locked) {
			var key = SeverityKeyFor((int)severity);
			var enabled = locked || m_filterState.IsSinkSeverityEnabled(sinkName, key);
			var vm = new SeverityFilterViewModel {
				Label = label, Severity = severity, Icon = icon, IsLocked = locked, IsEnabled = enabled,
				MaxDisplayCount = 99,
				PadBadge = true
			};
			vm.BumpCount(0);
			return vm;
		}

		var error = MakeSeverity("ERROR", 3, LucideIconKind.OctagonX, true);
		var warning = MakeSeverity("WARN", 2, LucideIconKind.TriangleAlert, false);
		var info = MakeSeverity("INFO", 1, LucideIconKind.Info, false);
		var trace = MakeSeverity("TRACE", 0, LucideIconKind.MessageSquare, false);

		var sinkVm = new SinkFilterViewModel {
			Name = sinkName,
			SeverityByBucket = [trace, info, warning, error],
			Severities = [error, warning, info, trace]
		};

		foreach (var s in sinkVm.SeverityByBucket) s.OnToggled = severity => OnSinkSeverityToggled(sinkVm, severity);
		sinkVm.RecomputeQuickToggleState();

		m_sinksByName[sinkName] = sinkVm;

		var insertAt = 0;
		while (insertAt < Sinks.Count &&
		       string.Compare(Sinks[insertAt].Name, sinkName, StringComparison.OrdinalIgnoreCase) < 0)
			insertAt++;
		Sinks.Insert(insertAt, sinkVm);

		return sinkVm;
	}

	/**
	 * @brief A toolbar toggle changed: save it and refilter
	 * @param severity  The toggle
	 */
	private void OnSeverityToggled(SeverityFilterViewModel severity) {
		m_severityEnabled[severity.Severity] = severity.IsEnabled;
		m_filterState.SetSeverity(SeverityKeyFor((int)severity.Severity), severity.IsEnabled);
		RebuildRows();
	}

	/**
	 * @brief A sink toggle changed: update the sink's quick toggle, and save and refilter unless a batch change is in progress
	 * @param sink      Sink row
	 * @param severity  The toggle
	 */
	private void OnSinkSeverityToggled(SinkFilterViewModel sink, SeverityFilterViewModel severity) {
		sink.RecomputeQuickToggleState();
		if (m_suppressSinkRebuild) return;
		m_filterState.SetSinkSeverity(sink.Name, SeverityKeyFor((int)severity.Severity), severity.IsEnabled);
		RebuildRows();
	}

	/**
	 * @brief Saved-state key of a bucket
	 * @param bucket  0..3
	 * @return `trace`, `info`, `warning` or `error`
	 */
	private static string SeverityKeyFor(int bucket) {
		return bucket switch {
			3 => SeverityKeyError,
			2 => SeverityKeyWarning,
			1 => SeverityKeyInfo,
			_ => SeverityKeyTrace
		};
	}

	/**
	 * @brief Refilters the whole history into Rows and rebuilds the scrollbar markers
	 *
	 * O(n) over every entry ever received, run after each flush and filter
	 * change. Fine for tens of thousands of lines; it's the reason a session
	 * with millions of trace lines feels sluggish.
	 */
	private void RebuildRows() {
		// One pass builds the filtered list and remembers where warnings and
		// errors landed in it, so the markers don't need a second scan.
		var filtered = new List<LogEntry>(m_all.Count);
		var warningIndices = new List<int>();
		var errorIndices = new List<int>();

		foreach (var e in m_all) {
			if (!Matches(e)) continue;

			var bucket = SeverityBucket(e.Severity);
			if (bucket == 3) errorIndices.Add(filtered.Count);
			else if (bucket == 2) warningIndices.Add(filtered.Count);
			filtered.Add(e);
		}

		Rows.ResetTo(filtered);
		RowCount = filtered.Count;
		ScrollMarkers = BuildScrollMarkers(filtered.Count, warningIndices, errorIndices);
		if (AutoScroll) ScrollToNewestRequested?.Invoke();
	}

	/**
	 * @brief Turns filtered-list indices into scrollbar markers, errors are added last so they draw over warnings
	 * @param total           Visible row count
	 * @param warningIndices  Oldest-first indices of warnings
	 * @param errorIndices    Oldest-first indices of errors and criticals
	 * @return Markers with display (newest-first) indices
	 */
	private static IReadOnlyList<ScrollMarker> BuildScrollMarkers(
		int total, List<int> warningIndices, List<int> errorIndices) {
		if (total == 0 || (warningIndices.Count == 0 && errorIndices.Count == 0)) return [];

		var markers = new List<ScrollMarker>(warningIndices.Count + errorIndices.Count);
		foreach (var i in warningIndices) markers.Add(new ScrollMarker(total - 1 - i, "Orange"));
		foreach (var i in errorIndices) markers.Add(new ScrollMarker(total - 1 - i, "Red"));
		return markers;
	}

	/**
	 * @brief The visibility test: global severity, then the sink's severity, then every search token
	 * @param e  Entry
	 * @return True if the row should show
	 */
	private bool Matches(LogEntry e) {
		var bucket = SeverityBucket(e.Severity);
		if (!m_severityEnabled[bucket]) return false;
		if (m_sinksByName.TryGetValue(e.Sink, out var sinkVm) && !sinkVm.IsSeverityEnabled(bucket)) return false;

		foreach (var token in m_searchTokens)
			if (!e.SearchBlob.Contains(token, StringComparison.OrdinalIgnoreCase))
				return false;

		return true;
	}

	/**
	 * @brief Maps an engine severity to a filter bucket, critical (4) and anything higher go to error
	 * @param severity  Engine severity
	 * @return 0..3
	 */
	private static int SeverityBucket(uint severity) {
		return severity <= 3 ? (int)severity : 3;
	}
}
