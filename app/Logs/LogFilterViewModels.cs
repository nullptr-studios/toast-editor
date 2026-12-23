/**
 * @file LogFilterViewModels.cs
 * @author Xein
 * @date 28 Jul 2026
 * @brief View models for the severity toggle buttons and the per-sink filter rows of the Logs panel
 * @ingroup editor_logs
 */

using System;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Lucide.Avalonia;

namespace editor.Logger;

/**
 * @brief One severity toggle with a count badge
 *
 * Used twice: as the four big buttons in the toolbar (ERROR, WARN, INFO,
 * TRACE, counting every line received) and as the small buttons on each
 * sink row in the Filter flyout (counting that sink's lines).
 *
 * @ingroup editor_logs
 */
public partial class SeverityFilterViewModel : ObservableObject {
	[ObservableProperty] private string m_badge = "0";

	[ObservableProperty] private bool m_isEnabled = true;
	public required string Label { get; init; }
	public required uint Severity { get; init; }
	public required LucideIconKind Icon { get; init; }

	public bool IsLocked { get; init; }
	public int MaxDisplayCount { get; init; } = 999;
	public bool PadBadge { get; init; }

	public Action<SeverityFilterViewModel>? OnToggled { get; set; }

	/**
	 * @brief Bounces locked toggles back on, otherwise notifies OnToggled
	 * @param value  New state
	 */
	partial void OnIsEnabledChanged(bool value) {
		if (IsLocked && !value) {
			IsEnabled = true; // reject
			return;
		}

		OnToggled?.Invoke(this);
	}

	/**
	 * @brief Sets the badge to a count, the caller keeps the count; this only formats it
	 * @param count  Lines received so far
	 */
	public void BumpCount(long count) {
		var text = count > MaxDisplayCount ? $"{MaxDisplayCount}+" : count.ToString(CultureInfo.InvariantCulture);
		Badge = PadBadge ? PadCenter(text) : text;
	}

	// " 9 ", "99 ", "99+"
	/**
	 * @brief Centers text in a field one wider than MaxDisplayCount's digits
	 * @param text  Count text
	 * @return Padded text
	 */
	private string PadCenter(string text) {
		var width = MaxDisplayCount.ToString(CultureInfo.InvariantCulture).Length + 1;
		var pad = width - text.Length;
		if (pad <= 0) return text;
		var left = pad / 2;
		return new string(' ', left) + text + new string(' ', pad - left);
	}
}

/**
 * @brief One row in the Sinks list of the Filter flyout: a sink name, a tri-state quick toggle and four severity buttons
 *
 * Sinks appear the first time a line from them arrives, sorted by name. The
 * per-sink filter is applied on top of the global severity toggles: a line
 * shows only when both allow it.
 *
 * @ingroup editor_logs
 */
public partial class SinkFilterViewModel : ObservableObject {
	private readonly long[] m_counts = new long[4];

	[ObservableProperty] private bool? m_quickToggleState = true;

	public required string Name { get; init; }
	public required SeverityFilterViewModel[] SeverityByBucket { get; init; }
	public required ObservableCollection<SeverityFilterViewModel> Severities { get; init; }

	/**
	 * @brief Checks one bucket of this sink
	 * @param bucket  0..3
	 * @return Whether the sink shows it
	 */
	public bool IsSeverityEnabled(int bucket) {
		return SeverityByBucket[bucket].IsEnabled;
	}

	/**
	 * @brief Counts one more line in a bucket and updates its badge
	 * @param bucket  0..3
	 */
	public void BumpCount(int bucket) {
		SeverityByBucket[bucket].BumpCount(++m_counts[bucket]);
	}

	public void RecomputeQuickToggleState() {
		var warning = SeverityByBucket[2].IsEnabled;
		var info = SeverityByBucket[1].IsEnabled;
		var trace = SeverityByBucket[0].IsEnabled;

		QuickToggleState = warning && info && trace ? true : !warning && !info && !trace ? false : null;
	}
}
