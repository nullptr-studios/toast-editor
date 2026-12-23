/**
 * @file TerminalReader.cs
 * @author Xein
 * @date 13 Nov 2026
 * @brief Reads a child process's terminal output into clean lines, handling progress bars and color codes
 * @ingroup editor_components
 */

using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace editor.Components.Modals;

/**
 * @brief Turns raw console output (ANSI escapes, `\r` progress redraws) into lines for the loader console
 *
 * Finished lines are logged as-is. A line still being written (a progress bar that redraws with
 * `\r`) is logged with LivePrefix in front each time a read ends, so the consumer can replace the
 * last console line instead of appending. LoaderViewModel does that.
 * @threadsafe Stateless; each Pump call only touches its own reader.
 * @ingroup editor_components
 */
public static class TerminalReader {
	public const char LivePrefix = '\r';

	/**
	 * @brief Reads @p reader to the end, logging lines as they finish; blocks
	 * @param reader Process stream
	 * @param log Receives each line, or LivePrefix + partial line
	 */
	public static void Pump(StreamReader reader, Action<string> log) {
		// State carried across reads: the line so far, whether a bare \r means the next character
		// starts the line over, and where we are inside an escape sequence.
		var line = new StringBuilder();
		var overwrite = false;
		var buffer = new char[1024];
		var escape = Escape.None;
		int read;

		while ((read = reader.Read(buffer, 0, buffer.Length)) > 0) {
			for (var i = 0; i < read; i++) {
				var c = buffer[i];

				// Skip escape sequences: ESC [ ... final byte (@..~) for CSI colors and cursor
				// moves, ESC ] ... BEL for OSC titles. Anything else after ESC ends it at once.
				switch (escape) {
					case Escape.Start:
						escape = c switch { '[' => Escape.Csi, ']' => Escape.Osc, _ => Escape.None };
						continue;
					case Escape.Csi:
						if (c is >= '@' and <= '~') escape = Escape.None;
						continue;
					case Escape.Osc:
						if (c is '\a') escape = Escape.None;
						continue;
				}

				// \r doesn't clear right away: "\r\n" must still emit the line, so the clear waits
				// for the next printable character.
				switch (c) {
					case '\x1b': escape = Escape.Start; break;
					case '\r': overwrite = true; break;
					case '\n':
						log(line.ToString());
						line.Clear();
						overwrite = false;
						break;
					default:
						if (overwrite) {
							line.Clear();
							overwrite = false;
						}
						line.Append(c);
						break;
				}
			}

			// End of this chunk: show the unfinished line as live so progress is visible.
			if (line.Length > 0) log(LivePrefix + line.ToString());
		}

		// Stream closed: whatever is left is a final line without a newline.
		if (line.Length > 0) log(line.ToString());
	}

	// runs the process to the end sending its output through log
	/**
	 * @brief Starts @p proc with redirected output and pumps both streams until it exits, blocks
	 *
	 * stderr is pumped on a worker thread, stdout on the calling one, so @p log is called from two
	 * threads and must be thread-safe.
	 * @param proc Configured but not started process
	 * @param log Receives stdout and stderr lines
	 * @param onStderr Also receives finished (non-live) stderr lines, for error reports
	 * @return The exit code
	 */
	public static int Run(Process proc, Action<string> log, Action<string>? onStderr = null) {
		proc.StartInfo.RedirectStandardOutput = true;
		proc.StartInfo.RedirectStandardError = true;
		// the packer and xmake write UTF-8; the default (the OEM code page on Windows) turned their arrows into mojibake
		proc.StartInfo.StandardOutputEncoding = new UTF8Encoding(false);
		proc.StartInfo.StandardErrorEncoding = new UTF8Encoding(false);
		proc.Start();

		var err = Task.Run(() => Pump(proc.StandardError, l => {
			log(l);
			if (onStderr is not null && l.Length > 0 && l[0] != LivePrefix) onStderr(l);
		}));
		Pump(proc.StandardOutput, log);
		err.Wait();
		proc.WaitForExit();
		return proc.ExitCode;
	}

	/**
	 * @brief Escape sequence parser state
	 * @ingroup editor_components
	 */
	private enum Escape {
		None,
		Start,
		Csi,
		Osc
	}
}
