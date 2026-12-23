/**
 * @file Log.cs
 * @author Xein
 * @date 23 Jun 2026
 * @brief Editor logging through the engine's log sinks.
 * @ingroup editor_engine
 */

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace editor.Engine;

/**
 * @brief Writes C# log lines into the engine log under the `Editor` sink
 *
 * They end up in the same places as C++ logs: the Logs panel, the log server
 * and the log file. File name and line are filled in by the compiler.
 * Before the engine DLL can be found (no SDK selected yet), each call falls
 * back to `Console.WriteLine`.
 *
 * @code
 * Log.Info("Imported 3 textures");
 * Log.Warn($"{path} has no .meta, skipped");
 * @endcode
 *
 * Extensions can use this directly or IEditorHost.Log(), which prefixes the
 * extension id.
 *
 * @ingroup editor_engine
 * @threadsafe
 * @see @ref manual_logging
 */
public static partial class Log {
	/**
	 * @brief Logs at trace level
	 * @param message     Text
	 * @param fileName    Filled by the compiler
	 * @param lineNumber  Filled by the compiler
	 */
	public static void Trace(
		string message, [CallerFilePath] string fileName = "", [CallerLineNumber] int lineNumber = 0) {
		Dispatch(toast_trace, message, Path.GetFileName(fileName), (uint)lineNumber);
	}

	/**
	 * @brief Logs a trace line with a collapsible details block in the Logs panel
	 * @param message     One-line text
	 * @param details     Long text shown when expanded
	 * @param fileName    Filled by the compiler
	 * @param lineNumber  Filled by the compiler
	 */
	public static void TraceDetails(
		string message, string details, [CallerFilePath] string fileName = "", [CallerLineNumber] int lineNumber = 0) {
		try {
			toast_trace_details("Editor", message, details, Path.GetFileName(fileName), (uint)lineNumber);
		} catch (DllNotFoundException) {
			Console.WriteLine(message);
		}
	}

	/**
	 * @brief Logs at info level
	 * @param message     Text
	 * @param fileName    Filled by the compiler
	 * @param lineNumber  Filled by the compiler
	 */
	public static void Info(
		string message, [CallerFilePath] string fileName = "", [CallerLineNumber] int lineNumber = 0) {
		Dispatch(toast_info, message, Path.GetFileName(fileName), (uint)lineNumber);
	}

	/**
	 * @brief Logs a warning
	 * @param message     Text
	 * @param fileName    Filled by the compiler
	 * @param lineNumber  Filled by the compiler
	 */
	public static void Warn(
		string message, [CallerFilePath] string fileName = "", [CallerLineNumber] int lineNumber = 0) {
		Dispatch(toast_warn, message, Path.GetFileName(fileName), (uint)lineNumber);
	}

	/**
	 * @brief Logs an error
	 * @param message     Text
	 * @param fileName    Filled by the compiler
	 * @param lineNumber  Filled by the compiler
	 */
	public static void Error(
		string message, [CallerFilePath] string fileName = "", [CallerLineNumber] int lineNumber = 0) {
		Dispatch(toast_error, message, Path.GetFileName(fileName), (uint)lineNumber);
	}

	/**
	 * @brief Logs a critical error, doesn't stop anything by itself
	 * @param message     Text
	 * @param fileName    Filled by the compiler
	 * @param lineNumber  Filled by the compiler
	 */
	public static void Critical(
		string message, [CallerFilePath] string fileName = "", [CallerLineNumber] int lineNumber = 0) {
		Dispatch(toast_critical, message, Path.GetFileName(fileName), (uint)lineNumber);
	}

	public static void InvalidateBacktraceCache() {
		try {
			toast_log_invalidate_backtraces();
		} catch (DllNotFoundException) {
		}
	}

	/**
	 * @brief Calls an engine log export, or prints to the console when the DLL isn't there
	 * @param sink        Engine export to call
	 * @param message     Text
	 * @param fileName    Source file name
	 * @param lineNumber  Source line
	 */
	private static void Dispatch(
		Action<string, string, string, uint> sink, string message, string fileName, uint lineNumber) {
		try {
			sink("Editor", message, Path.GetFileName(fileName), lineNumber);
		} catch (DllNotFoundException) {
			Console.WriteLine(message);
		}
	}

	/**
	 * @brief Engine export
	 * @param sink        Sink name
	 * @param message     Text
	 * @param fileName    File
	 * @param lineNumber  Line
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_trace(string sink, string message, string fileName, uint lineNumber);

	/**
	 * @brief Engine export
	 * @param sink        Sink name
	 * @param message     Text
	 * @param details     Details block
	 * @param fileName    File
	 * @param lineNumber  Line
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_trace_details(string sink, string message, string details, string fileName, uint lineNumber);

	/**
	 * @brief Engine export
	 * @param sink        Sink name
	 * @param message     Text
	 * @param fileName    File
	 * @param lineNumber  Line
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_info(string sink, string message, string fileName, uint lineNumber);

	/**
	 * @brief Engine export
	 * @param sink        Sink name
	 * @param message     Text
	 * @param fileName    File
	 * @param lineNumber  Line
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_warn(string sink, string message, string fileName, uint lineNumber);

	/**
	 * @brief Engine export
	 * @param sink        Sink name
	 * @param message     Text
	 * @param fileName    File
	 * @param lineNumber  Line
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_error(string sink, string message, string fileName, uint lineNumber);

	/**
	 * @brief Engine export
	 * @param sink        Sink name
	 * @param message     Text
	 * @param fileName    File
	 * @param lineNumber  Line
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_critical(string sink, string message, string fileName, uint lineNumber);

	[LibraryImport("toast_engine")]
	private static partial void toast_log_invalidate_backtraces();
}
