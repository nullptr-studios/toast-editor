/**
 * @file Logger.cs
 * @author Xein
 * @date 14 May 2026
 * @brief TCP client that receives log batches from the log server for the Logs panel.
 * @ingroup editor_logs
 */

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using editor.Engine;
using Proto.Logging;

namespace editor.Logger;

/**
 * @brief Connects to the log server's viewer port (`127.0.0.1:12801`) and turns its frames into LogEntry batches
 *
 * The engine doesn't talk to the editor directly. It spawns `log_server`
 * (shipped in the SDK and copied next to the editor) and sends logs to it on
 * port 12800; the server keeps the history and fans it out to viewers on
 * 12801. When this client connects it first receives the whole history, then
 * live batches. So opening the Logs panel late doesn't lose anything.
 *
 * Wire format: each frame is a 4-byte big-endian length followed by a
 * protobuf `Proto.Logging.LogBatch`. A zero-length frame is skipped.
 *
 * It connects once. If the server isn't up yet, or goes away, the loop logs
 * the error and ends; there's no retry, so the panel stays empty until the
 * editor restarts. That's a known gap.
 *
 * @threadsafe OnLogReceived fires on a thread-pool thread, never the UI thread.
 * @see @ref editor_logs, @ref tools_log_server
 * @ingroup editor_logs
 */
public class LogClient {
	private TcpClient? m_client;
	private CancellationTokenSource? m_cts;
	private readonly Dictionary<string, string> m_backtraces = []; // listenLoop only
	public event Action<List<LogEntry>>? OnLogReceived;

	public void start() {
		m_cts = new CancellationTokenSource();
		Log.Trace("Starting TCP loop");
		Task.Run(() => listenLoop(m_cts.Token));
	}

	public void stop() {
		m_cts?.Cancel();
		m_client?.Close();
	}

	/**
	 * @brief Connects, then reads frames until canceled or the server closes the socket
	 * @param token  Cancellation from stop()
	 * @return Task that ends with the connection
	 */
	private async Task listenLoop(CancellationToken token) {
		// Framing loop: read the 4-byte length, then exactly that many bytes,
		// then decode. readExactlyAsync loops over short reads, which TCP is
		// allowed to give us at any size. Errors end the loop for good; an EOF
		// is the normal "server exited" case and only logs at Info.
		try {
			m_client = new TcpClient();
			await m_client.ConnectAsync("127.0.0.1", 12801, token);
			Log.Trace("Connected");
			using var stream = m_client.GetStream();

			var length_buffer = new byte[4];

			while (!token.IsCancellationRequested) {
				await readExactlyAsync(stream, length_buffer, 4, token);
				var message_length = BinaryPrimitives.ReadUInt32BigEndian(length_buffer);
				if (message_length == 0) continue;

				var message_buffer = new byte[message_length];
				await readExactlyAsync(stream, message_buffer, (int)message_length, token);
				var proto_batch = LogBatch.Parser.ParseFrom(message_buffer);
				// Engine.Log($"Received {proto_batch.Logs.Count} logs");

				List<LogEntry> batch = [];
				foreach (var log_data in proto_batch.Logs) {
					var entry = new LogEntry(
						log_data.Timestamp,
						(uint)log_data.Severity,
						log_data.Filepath,
						log_data.LineNumber,
						log_data.Sink,
						log_data.Message,
						log_data.Details,
						internBacktrace(log_data.Backtrace));
					batch.Add(entry);
				}

				OnLogReceived?.Invoke(batch);
			}
		} catch (EndOfStreamException) {
			Log.Info("Rust server closed connection");
		} catch (Exception ex) when (ex is not OperationCanceledException) {
			Log.Error($"Error in TCP loop: {ex.Message}");
		} finally {
			m_client?.Close();
		}
	}

	/**
	 * @brief Returns a shared instance for repeated backtraces
	 *
	 * The same error logged every frame carries the same multi-kilobyte
	 * backtrace each time; interning keeps one copy. The table is never
	 * cleared, so it grows with the number of distinct traces.
	 *
	 * @param backtrace  Trace text
	 * @return The first instance seen with this text
	 */
	private string internBacktrace(string backtrace) {
		if (backtrace.Length == 0) return backtrace;
		if (m_backtraces.TryGetValue(backtrace, out var existing)) return existing;
		m_backtraces.Add(backtrace, backtrace);
		return backtrace;
	}

	/**
	 * @brief Reads exactly @p bytesToRead bytes into @p buffer
	 * @param stream       Socket stream
	 * @param buffer       Destination, at least @p bytesToRead long
	 * @param bytesToRead  Bytes wanted
	 * @param token        Cancellation
	 * @return Task that finishes when the buffer is full
	 * @throws EndOfStreamException if the server closes the connection mid-read
	 */
	private static async Task readExactlyAsync(
		NetworkStream stream, byte[] buffer, int bytesToRead, CancellationToken token) {
		var total_bytes_read = 0;
		while (total_bytes_read < bytesToRead) {
			var bytes_read =
				await stream.ReadAsync(buffer.AsMemory(total_bytes_read, bytesToRead - total_bytes_read), token);
			if (bytes_read == 0) throw new EndOfStreamException("TCP connection closed unexpectedly while reading");
			total_bytes_read += bytes_read;
		}
	}
}
