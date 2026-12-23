/**
 * @file LogCsv.cs
 * @author Xein
 * @date 28 Jul 2026
 * @brief CSV formatting of log entries, used by the Copy actions in the Logs panel
 * @ingroup editor_logs
 */

using System;
using System.Buffers;
using System.Globalization;
using System.Text;

namespace editor.Logger;

/**
 * @brief Turns a LogEntry into one RFC 4180 CSV line, and severity numbers into names
 *
 * "Copy" in the Logs panel and the detail window puts one of these lines on
 * the clipboard, so you can paste a log into a spreadsheet or a bug report.
 * The timestamp stays as raw Unix nanoseconds.
 *
 * @ingroup editor_logs
 */
internal static class LogCsv {
	public const string Header = "Timestamp,Severity,Filepath,Line,Sink,Message,Details,Backtrace";

	private static readonly string[] s_severityNames = ["TRACE", "INFO", "WARNING", "ERROR", "CRITICAL"];

	private static readonly SearchValues<char> s_mustQuote = SearchValues.Create(",\"\r\n");

	/**
	 * @brief Maps an engine severity to its name
	 * @param severity  0 trace, 1 info, 2 warning, 3 error, 4 critical
	 * @return The name, or `UNKNOWN` outside 0..4
	 */
	public static string SeverityName(uint severity) {
		return severity < (uint)s_severityNames.Length ? s_severityNames[severity] : "UNKNOWN";
	}

	/**
	 * @brief Formats an entry as one CSV line in Header order, without a line break
	 * @param entry  Log entry
	 * @return The CSV line, multi-line messages stay inside one quoted field
	 */
	public static string ToCsvLine(LogEntry entry) {
		var sb = new StringBuilder(160);
		AppendField(sb, entry.TimestampNanos.ToString(CultureInfo.InvariantCulture));
		sb.Append(',');
		AppendField(sb, SeverityName(entry.Severity));
		sb.Append(',');
		AppendField(sb, entry.Filepath);
		sb.Append(',');
		AppendField(sb, entry.Line.ToString(CultureInfo.InvariantCulture));
		sb.Append(',');
		AppendField(sb, entry.Sink);
		sb.Append(',');
		AppendField(sb, entry.Message);
		sb.Append(',');
		AppendField(sb, entry.Details);
		sb.Append(',');
		AppendField(sb, entry.Backtrace);
		return sb.ToString();
	}

	/**
	 * @brief Appends a field, quoting it and doubling inner quotes only when needed
	 * @param sb     Line being built
	 * @param field  Raw value
	 */
	private static void AppendField(StringBuilder sb, string field) {
		if (field.AsSpan().IndexOfAny(s_mustQuote) < 0) {
			sb.Append(field);
			return;
		}

		sb.Append('"');
		foreach (var c in field) {
			if (c == '"')
				sb.Append('"');
			sb.Append(c);
		}

		sb.Append('"');
	}
}
