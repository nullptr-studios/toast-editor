/**
 * @file GitAskpass.cs
 * @author dario
 * @date 13 Oct 2026
 * @brief Routes git and ssh credential prompts (passwords, tokens, SSH key passphrases) to an editor modal
 * @ingroup editor_git
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace editor.Git;

/**
 * @brief The editor's own askpass helper, so git never needs a terminal for credentials
 *
 * How it works:
 * 1. For each git run, BeginRun points `GIT_ASKPASS` and `SSH_ASKPASS` (with
 *    `SSH_ASKPASS_REQUIRE=force`) at the editor executable itself and passes
 *    a named pipe name and a run id in `TOAST_ASKPASS_PIPE` / `TOAST_ASKPASS_RUN`.
 * 2. When git or ssh needs a secret it starts that executable with the
 *    prompt as arguments. Program.Main sees IsHelperInvocation and calls
 *    RunHelper instead of starting the UI.
 * 3. The helper sends run id, ssh pid and prompt over the pipe; the editor
 *    shows GitPassphraseModal and sends back the answer, which the helper
 *    prints to stdout for git.
 *
 * Answers are remembered per prompt text for the editor session (in memory
 * only) so a pull that asks five times asks you once. If ssh asks the same
 * prompt again in one run, the cached answer was wrong: we drop it and
 * show the modal with a "wrong passphrase" hint. Canceling a prompt
 * declines it for the session until the next user-started pull, push or
 * lock (AllowDeclinedPrompts), so background fetches don't keep popping
 * modals. While a modal is open the run's timeout is paused.
 *
 * @threadsafe All shared state is behind one lock; the pipe server runs on the thread pool.
 * @ingroup editor_git
 * @see GitPassphraseModal, GitRunner
 */
public static class GitAskpass {
	private const string k_pipeVariable = "TOAST_ASKPASS_PIPE";
	private const string k_runVariable = "TOAST_ASKPASS_RUN";

	private static readonly UTF8Encoding s_utf8 = new(false);
	private static readonly string s_pipeName = $"toast-askpass-{Environment.ProcessId}-{Guid.NewGuid():N}";
	private static readonly Lazy<string?> s_helper = new(ResolveHelper);

	private static readonly object s_lock = new();
	private static readonly Dictionary<string, string> s_answers = new();
	private static readonly Dictionary<string, Task<string?>> s_pending = new();
	private static readonly HashSet<string> s_declined = new();
	private static readonly Dictionary<string, Run> s_runs = new();
	private static bool s_serving;
	private static long s_nextRun;

	/**
	 * @brief State of one git run: prompts seen so far, and the timeout to pause while a modal is open
	 * @param timeout   The run's timeout source
	 * @param duration  The run's full timeout, restarted on Resume
	 */
	private sealed class Run(CancellationTokenSource timeout, TimeSpan duration) {
		public readonly Dictionary<string, int> Asked = new();
		private int m_waiting;

		public void Pause() {
			if (m_waiting++ == 0) timeout.CancelAfter(Timeout.Infinite);
		}

		public void Resume() {
			if (--m_waiting == 0) timeout.CancelAfter(duration);
		}
	}

	public static bool IsHelperInvocation => Environment.GetEnvironmentVariable(k_pipeVariable) is { Length: > 0 };

	/**
	 * @brief Registers a git run and sets the askpass env vars on its start info, starts the pipe server on first use
	 * @param psi       Start info to edit
	 * @param timeout   The run's timeout source, paused while a modal is open
	 * @param duration  The run's timeout length
	 * @return Run id for EndRun, or null when no helper executable was found
	 */
	public static string? BeginRun(ProcessStartInfo psi, CancellationTokenSource timeout, TimeSpan duration) {
		if (s_helper.Value is not { } helper) return null;

		string id;
		lock (s_lock) {
			if (!s_serving) {
				s_serving = true;
				_ = Task.Run(ServeAsync);
			}

			id = (++s_nextRun).ToString();
			s_runs[id] = new Run(timeout, duration);
		}

		psi.Environment["SSH_ASKPASS"] = helper;
		psi.Environment["SSH_ASKPASS_REQUIRE"] = "force";
		psi.Environment["GIT_ASKPASS"] = helper;
		psi.Environment[k_pipeVariable] = s_pipeName;
		psi.Environment[k_runVariable] = id;
		return id;
	}

	/**
	 * @brief Forgets a finished run
	 * @param id  Id from BeginRun; null does nothing
	 */
	public static void EndRun(string? id) {
		if (id is null) return;
		lock (s_lock) s_runs.Remove(id);
	}

	public static void AllowDeclinedPrompts() {
		lock (s_lock) s_declined.Clear();
	}

	/**
	 * @brief Entry point when the editor runs as the askpass helper: asks the editor over the pipe and prints the answer
	 *
	 * @code
	 * // Program.Main
	 * if (GitAskpass.IsHelperInvocation) return GitAskpass.RunHelper(args);
	 * @endcode
	 *
	 * @param args  The prompt, as git or ssh passed it
	 * @return 0 with the answer on stdout, 1 when canceled or the editor can't be reached (the reason goes to stderr, which git logs)
	 */
	public static int RunHelper(string[] args) {
		// ssh only wants an acknowledgement for informational prompts
		if (Environment.GetEnvironmentVariable("SSH_ASKPASS_PROMPT") == "none") return 0;

		var prompt = string.Join(' ', args).ReplaceLineEndings(" ").Trim();
		try {
			using var pipe = new NamedPipeClientStream(".", Environment.GetEnvironmentVariable(k_pipeVariable)!,
				PipeDirection.InOut, PipeOptions.CurrentUserOnly);
			pipe.Connect(5000);

			using var writer = new StreamWriter(pipe, s_utf8, leaveOpen: true) { NewLine = "\n", AutoFlush = true };
			writer.WriteLine(Environment.GetEnvironmentVariable(k_runVariable) ?? "");
			writer.WriteLine(FindSshProcess());
			writer.WriteLine(prompt);

			using var reader = new StreamReader(pipe, s_utf8, leaveOpen: true);
			var status = reader.ReadLine();
			if (status != "1") return Fail(status is null ? "the editor closed the pipe without answering" : "cancelled");

			using var stdout = Console.OpenStandardOutput();
			stdout.Write(s_utf8.GetBytes((reader.ReadLine() ?? "") + "\n"));
			stdout.Flush();
			return 0;
		} catch (Exception e) {
			return Fail(e.Message);
		}
	}

	/**
	 * @brief Finds the ssh process that started this helper, so repeated prompts from the same connection count as retries
	 *
	 * MSYS ssh forks before launching askpass, so the ssh owning the
	 * connection can be one process further up; we climb up to 8 `ssh`
	 * parents and take the topmost.
	 *
	 * @return Its pid, or 0 when the parent isn't ssh (an HTTPS credential prompt from git)
	 */
	private static int FindSshProcess() {
		try {
			var tree = OperatingSystem.IsWindows() ? WindowsProcessTree() : ProcProcessTree();
			var ssh = 0;
			if (!tree.TryGetValue(Environment.ProcessId, out var self)) return 0;

			var pid = self.Parent;
			for (var depth = 0; depth < 8 && tree.TryGetValue(pid, out var entry) && entry.Name == "ssh"; depth++) {
				ssh = pid;
				pid = entry.Parent;
			}

			return ssh;
		} catch {
			return 0;
		}
	}

	/**
	 * @brief Reads every process's parent and name from `/proc/<pid>/stat` (Linux)
	 * @return pid to (parent pid, command name)
	 */
	private static Dictionary<int, (int Parent, string Name)> ProcProcessTree() {
		// The name is in parentheses and may itself contain spaces or ')',
		// so we cut at the *last* ')' and split the rest: field 0 is the
		// state, field 1 the parent pid.
		var tree = new Dictionary<int, (int, string)>();
		foreach (var dir in Directory.EnumerateDirectories("/proc")) {
			if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
			try {
				// pid (comm) state ppid
				var stat = File.ReadAllText(Path.Combine(dir, "stat"));
				var open = stat.IndexOf('(');
				var close = stat.LastIndexOf(')');
				var rest = stat[(close + 2)..].Split(' ');
				tree[pid] = (int.Parse(rest[1]), stat[(open + 1)..close]);
			} catch (IOException) {
				// exited while listing
			}
		}

		return tree;
	}

	/**
	 * @brief Reads every process's parent and lower-case exe name with a Toolhelp32 snapshot (Windows)
	 * @return pid to (parent pid, name without extension)
	 */
	private static Dictionary<int, (int Parent, string Name)> WindowsProcessTree() {
		var tree = new Dictionary<int, (int, string)>();
		var snapshot = CreateToolhelp32Snapshot(k_snapProcess, 0);
		if (snapshot == new IntPtr(-1)) return tree;

		try {
			var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
			for (var ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry)) {
				var name = Path.GetFileNameWithoutExtension(entry.ExeFile).ToLowerInvariant();
				tree[(int)entry.ProcessId] = ((int)entry.ParentProcessId, name);
			}
		} finally {
			CloseHandle(snapshot);
		}

		return tree;
	}

	private const uint k_snapProcess = 0x2;

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct ProcessEntry32 {
		public uint Size;
		public uint Usage;
		public uint ProcessId;
		public IntPtr DefaultHeapId;
		public uint ModuleId;
		public uint Threads;
		public uint ParentProcessId;
		public int PriorityClassBase;
		public uint Flags;

		[MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
		public string ExeFile;
	}

	/**
	 * @brief Win32 CreateToolhelp32Snapshot
	 * @param flags      Snapshot kind
	 * @param processId  0 for all
	 * @return Handle, or -1 on failure
	 */
	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

	/**
	 * @brief Win32 Process32FirstW
	 * @param snapshot  Snapshot handle
	 * @param entry     Filled in
	 * @return False when empty
	 */
	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

	/**
	 * @brief Win32 Process32NextW
	 * @param snapshot  Snapshot handle
	 * @param entry     Filled in
	 * @return False at the end
	 */
	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

	/**
	 * @brief Win32 CloseHandle
	 * @param handle  Handle
	 * @return Success
	 */
	[DllImport("kernel32.dll")]
	private static extern bool CloseHandle(IntPtr handle);

	/**
	 * @brief Writes `toast askpass <reason>` to stderr, which ssh forwards into the git error the editor logs
	 * @param reason  Why it failed
	 * @return 1
	 */
	private static int Fail(string reason) {
		try {
			using var stderr = Console.OpenStandardError();
			stderr.Write(s_utf8.GetBytes($"toast askpass {reason}\n"));
		} catch (IOException) {
		}

		return 1;
	}

	/**
	 * @brief Finds the executable git should start as askpass: this process, or the apphost next to the assembly under `dotnet exec`
	 * @return Path with forward slashes (MSYS ssh needs them), or null
	 */
	private static string? ResolveHelper() {
		var path = Environment.ProcessPath;
		if (path is null) return null;

		// under dotnet exec the apphost next to the assembly is the program
		if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) {
			var apphost = typeof(GitAskpass).Assembly.GetName().Name + (OperatingSystem.IsWindows() ? ".exe" : "");
			path = Path.Combine(AppContext.BaseDirectory, apphost);
			if (!File.Exists(path)) return null;
		}

		// msys ssh and native programs take forward slashes
		return path.Replace('\\', '/');
	}

	/**
	 * @brief Pipe server loop for the editor's lifetime: one server instance per connection, each handled on its own
	 * @return Never completes
	 */
	private static async Task ServeAsync() {
		// A fresh server stream per client so several git runs can ask at
		// once. The pipe is CurrentUserOnly, so other users on the machine
		// can't connect and read answers. A failed wait backs off 1 s.
		while (true) {
			var pipe = new NamedPipeServerStream(s_pipeName, PipeDirection.InOut,
				NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
				PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
			try {
				await pipe.WaitForConnectionAsync().ConfigureAwait(false);
			} catch (Exception) {
				await pipe.DisposeAsync().ConfigureAwait(false);
				await Task.Delay(1000).ConfigureAwait(false);
				continue;
			}

			_ = HandleAsync(pipe);
		}
	}

	/**
	 * @brief Serves one helper: reads run id, ssh pid and prompt, then replies `1` plus the answer, or `0` for canceled
	 * @param pipe  Connected pipe; disposed here
	 * @return Task
	 */
	private static async Task HandleAsync(NamedPipeServerStream pipe) {
		await using (pipe) {
			try {
				using var reader = new StreamReader(pipe, s_utf8, leaveOpen: true);
				var run = await reader.ReadLineAsync().ConfigureAwait(false) ?? "";
				var ssh = await reader.ReadLineAsync().ConfigureAwait(false) ?? "0";
				var prompt = await reader.ReadLineAsync().ConfigureAwait(false) ?? "";
				var answer = await AnswerAsync(run, ssh, prompt).ConfigureAwait(false);

				await using var writer = new StreamWriter(pipe, s_utf8, leaveOpen: true) { NewLine = "\n" };
				await writer.WriteLineAsync(answer is null ? "0" : "1").ConfigureAwait(false);
				if (answer is not null) await writer.WriteLineAsync(answer).ConfigureAwait(false);
				await writer.FlushAsync().ConfigureAwait(false);

				// closing the server end first can drop the reply on windows
				using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(5));
				await reader.ReadLineAsync(drain.Token).ConfigureAwait(false);
			} catch (OperationCanceledException) {
			} catch (IOException) {
				// git was killed while the modal was open
			}
		}
	}

	/**
	 * @brief Answers a prompt from the cache, or by showing (or joining) a modal
	 * @param runId   Run id from the helper
	 * @param ssh     ssh pid, "0" for non-ssh prompts
	 * @param prompt  Prompt text, also the cache key
	 * @return The answer, or null if the user canceled or the prompt is declined
	 */
	private static async Task<string?> AnswerAsync(string runId, string ssh, string prompt) {
		// Under the lock, decide what to do:
		// - An ssh prompt seen before in this run means the last answer was
		//   rejected: drop the cached answer and ask again with the hint.
		// - Otherwise a cached answer is returned at once, and a declined
		//   prompt is refused at once.
		// - Otherwise show the modal, or join one already open for the same
		//   prompt. Pause this run's timeout while waiting.
		// After the modal, only the call that owns the pending entry records
		// the outcome (answer cached, or prompt declined), and the timeout
		// resumes if the run is still alive.
		Run? run;
		Task<string?> pending;
		lock (s_lock) {
			run = s_runs.GetValueOrDefault(runId);
			var asked = 0;
			if (run is not null && ssh != "0") {
				var key = ssh + "\n" + prompt;
				asked = run.Asked.GetValueOrDefault(key);
				run.Asked[key] = asked + 1;
			}

			var rejected = asked > 0;
			if (rejected) s_answers.Remove(prompt);
			else if (s_answers.TryGetValue(prompt, out var cached)) return cached;
			else if (s_declined.Contains(prompt)) return null;

			if (!s_pending.TryGetValue(prompt, out var existing)) {
				existing = Dispatcher.UIThread.InvokeAsync(() => GitPassphraseModal.ShowAsync(prompt, rejected));
				s_pending[prompt] = existing;
			}

			pending = existing;
			run?.Pause();
		}

		string? answer = null;
		try {
			answer = await pending.ConfigureAwait(false);
		} finally {
			lock (s_lock) {
				if (s_pending.GetValueOrDefault(prompt) == pending) {
					s_pending.Remove(prompt);
					if (answer is null) s_declined.Add(prompt);
					else s_answers[prompt] = answer;
				}

				if (run is not null && s_runs.ContainsKey(runId)) run.Resume();
			}
		}

		return answer;
	}
}
