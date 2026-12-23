/**
 * @file LogEntry.cs
 * @author Xein
 * @date 28 Jul 2026
 * @brief One log line received from the log server, with its display strings precomputed
 * @ingroup editor_logs
 */

using System;
using System.Globalization;
using System.IO;
using editor.Engine;

namespace editor.Logger;

/**
 * @brief Immutable log line; everything the table binds to is computed once, in the constructor
 *
 * Entries are built on the LogClient's network thread, so the formatting
 * work (local time, file name, trimmed message, search blob) happens off the
 * UI thread. The panel keeps every entry it receives until you press Clear;
 * there's no cap.
 *
 * @ingroup editor_logs
 */
public sealed class LogEntry {
	private const char FieldSeparator = '';
	private static int s_maxLength = 500;
	private static long s_maxLengthRead;

	/**
	 * @brief Cut-off for DisplayMessage, from `editor.logs.max_message_length` clamped to 80..5000
	 *
	 * Re-read from the engine at most every 2 seconds, since it's asked once
	 * per entry. Changing the setting only affects lines that arrive afterwards.
	 * Not locked; a racy read just means an extra settings call.
	 */
	private static int MaxDisplayMessageLength {
		get {
			var now = Environment.TickCount64;
			if (now - s_maxLengthRead > 2000) {
				s_maxLengthRead = now;
				s_maxLength = (int)Math.Clamp(ToastSettings.Number("editor.logs.max_message_length", 500), 80, 5000);
			}

			return s_maxLength;
		}
	}

	/**
	 * @brief Builds an entry and its display strings
	 * @param timestampNanos  Unix time in nanoseconds, from the engine
	 * @param severity        0 trace, 1 info, 2 warning, 3 error, 4 critical
	 * @param filepath        Source file of the log call, as the engine compiled it
	 * @param line            Source line, 0 if unknown
	 * @param sink            Logger name, such as `engine` or an extension's name; the panel groups filters by it
	 * @param message         Full message text
	 * @param details         Optional extra text shown in the detail window
	 * @param backtrace       Optional stack trace, usually only on errors
	 */
	public LogEntry(ulong timestampNanos, uint severity, string filepath, uint line, string sink, string message,
		string details = "", string backtrace = "") {
		TimestampNanos = timestampNanos;
		Severity = severity;
		Filepath = filepath;
		Line = line;
		Sink = sink;
		Message = message;
		Details = details;
		Backtrace = backtrace;

		SeverityName = LogCsv.SeverityName(severity);
		SeverityShortName = severity switch {
			2 => "WARN",
			4 => "CRIT",
			_ => SeverityName
		};

		var local = DateTimeOffset.UnixEpoch.AddTicks((long)(timestampNanos / 100)).ToLocalTime();
		Time = local.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
		PreciseTime = local.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture); // microsecond precision
		AbsoluteTimestamp = local.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture);

		FileLine = line > 0 ? $"{filepath}:{line}" : filepath;
		var filename = Path.GetFileName(filepath.Replace('\\', '/'));
		DisplayFileLine = line > 0 ? $"{filename}:{line}" : filename;

		DisplayMessage = TrimForTable(message);
		SearchBlob = string.Join(FieldSeparator, SeverityName, sink, FileLine, message, details);
	}

	public ulong TimestampNanos { get; }
	public uint Severity { get; }
	public string Filepath { get; }
	public uint Line { get; }
	public string Sink { get; }
	public string Message { get; }
	public string Details { get; }
	public string Backtrace { get; }
	public bool HasDetails => Details.Length > 0;
	public bool HasBacktrace => Backtrace.Length > 0;

	public string SeverityName { get; }
	public string SeverityShortName { get; }
	public string Time { get; }
	public string PreciseTime { get; }
	public string AbsoluteTimestamp { get; }
	public string FileLine { get; }
	public string DisplayFileLine { get; }
	public string DisplayMessage { get; }
	public string SearchBlob { get; }

	/**
	 * @brief Flattens line breaks and trims a message for the table row
	 * @param message  Full message
	 * @return Single-line text, at most MaxDisplayMessageLength characters plus `…`
	 */
	private static string TrimForTable(string message) {
		var flattened = message.IndexOfAny(['\r', '\n']) < 0
			? message
			: message.Replace("\r\n", " ⏎ ").Replace('\r', '⏎').Replace('\n', '⏎');

		return flattened.Length > MaxDisplayMessageLength
			? string.Concat(flattened.AsSpan(0, MaxDisplayMessageLength), "…")
			: flattened;
	}
}
