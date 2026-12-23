/**
 * @file LogFilterState.cs
 * @author Xein
 * @date 28 Jul 2026
 * @brief Saved Logs panel filters, per project, in `cache://logs/filters.json`
 * @ingroup editor_logs
 */

using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using editor.Assets;

namespace editor.Logger;

/**
 * @brief Remembers which severities are shown, globally and per sink, across editor sessions
 *
 * The file lives at `<project>/.toast/logs/filters.json`. It stores the four
 * global toggles by name (`trace`, `info`, `warning`, `error`) and, per sink,
 * only the severities you've turned off. Sinks with nothing turned off aren't
 * in the file at all. Every change saves immediately; write failures are
 * ignored.
 *
 * Without a project open the state works in memory and never saves.
 *
 * @mainthread
 * @ingroup editor_logs
 */
public sealed class LogFilterState {
	private static readonly JsonSerializerOptions s_options = new() { PropertyNameCaseInsensitive = true };
	private readonly Model m_model;

	private readonly string m_path;

	/**
	 * @brief Wraps loaded data, use Load()
	 * @param path   Save path or empty
	 * @param model  Loaded or default data
	 */
	private LogFilterState(string path, Model model) {
		m_path = path;
		m_model = model;
	}

	/**
	 * @brief Loads the filters of the open project, a missing or corrupt file gives defaults
	 * @return The state
	 */
	public static LogFilterState Load() {
		if (!ProjectContext.IsInitialized) return new LogFilterState("", new Model());

		var path = ProjectContext.Resolve("cache://logs/filters.json");
		Model? data = null;
		try {
			if (File.Exists(path))
				data = JsonSerializer.Deserialize<Model>(File.ReadAllText(path), s_options);
		} catch {
			// corrupt cache, use defaults
		}

		return new LogFilterState(path, data ?? new Model());
	}

	/**
	 * @brief Reads a global severity toggle
	 * @param key             `trace`, `info`, `warning` or `error`
	 * @param defaultEnabled  Used when the file has no value (trace defaults off, the rest on)
	 * @return Whether that severity is shown
	 */
	public bool GetSeverity(string key, bool defaultEnabled) {
		return m_model.Severities.TryGetValue(key, out var v) ? v : defaultEnabled;
	}

	/**
	 * @brief Stores a global severity toggle and saves
	 * @param key      Severity key
	 * @param enabled  New state
	 */
	public void SetSeverity(string key, bool enabled) {
		m_model.Severities[key] = enabled;
		Save();
	}

	/**
	 * @brief Checks whether a sink shows a severity, everything is on unless turned off
	 * @param sink         Sink name
	 * @param severityKey  Severity key
	 * @return False only if that pair was switched off
	 */
	public bool IsSinkSeverityEnabled(string sink, string severityKey) {
		return !m_model.SinkSeverityOverrides.TryGetValue(sink, out var disabled) || !disabled.Contains(severityKey);
	}

	/**
	 * @brief Stores one per-sink toggle and saves
	 * @param sink         Sink name
	 * @param severityKey  Severity key
	 * @param enabled      New state
	 */
	public void SetSinkSeverity(string sink, string severityKey, bool enabled) {
		SetSinkSeverityCore(sink, severityKey, enabled);
		Save();
	}

	/**
	 * @brief Stores several toggles of one sink with a single save, used by the sink's quick toggle
	 * @param sink    Sink name
	 * @param values  Severity keys and their new states
	 */
	public void SetSinkSeverities(string sink, IEnumerable<(string SeverityKey, bool Enabled)> values) {
		foreach (var (severityKey, enabled) in values) SetSinkSeverityCore(sink, severityKey, enabled);
		Save();
	}

	public void ResetAllSinkSeverities() {
		m_model.SinkSeverityOverrides.Clear();
		Save();
	}

	/**
	 * @brief Updates the "disabled" list of a sink without saving
	 *
	 * Keeps the file minimal: a sink entry is created only when something is
	 * turned off and removed again once its list is empty.
	 *
	 * @param sink         Sink name
	 * @param severityKey  Severity key
	 * @param enabled      New state
	 */
	private void SetSinkSeverityCore(string sink, string severityKey, bool enabled) {
		if (!m_model.SinkSeverityOverrides.TryGetValue(sink, out var disabled)) {
			if (enabled) return; // already enabled by default
			disabled = [];
			m_model.SinkSeverityOverrides[sink] = disabled;
		}

		if (enabled) disabled.Remove(severityKey);
		else if (!disabled.Contains(severityKey)) disabled.Add(severityKey);

		if (disabled.Count == 0) m_model.SinkSeverityOverrides.Remove(sink);
	}

	private void Save() {
		if (string.IsNullOrEmpty(m_path)) return;
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(m_path)!);
			File.WriteAllText(m_path, JsonSerializer.Serialize(m_model, s_options));
		} catch {
			// best-effort
		}
	}

	/**
	 * @brief JSON shape of `filters.json`
	 *
	 * @code{.json}
	 * { "Version": 2, "Severities": { "trace": false }, "SinkSeverityOverrides": { "physics": ["info", "trace"] } }
	 * @endcode
	 */
	private sealed class Model {
		public int Version { get; set; } = 2;
		public Dictionary<string, bool> Severities { get; set; } = new();
		public Dictionary<string, List<string>> SinkSeverityOverrides { get; set; } = new();
	}
}
