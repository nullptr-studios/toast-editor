/**
 * @file GitRunner.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Runs the `git` executable with redirected output, timeouts, and credential prompts routed to the editor
 * @ingroup editor_git
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace editor.Git;

/**
 * @brief Starts git processes for the editor
 *
 * Every run:
 * - uses `git` from PATH (there's no bundled git);
 * - never asks on a terminal (`GIT_TERMINAL_PROMPT=0`, `GCM_INTERACTIVE=never`);
 *   username, password and passphrase prompts go through GitAskpass instead;
 * - sets `GIT_OPTIONAL_LOCKS=0` so a background `git status` doesn't fight
 *   your terminal for `index.lock`;
 * - is killed (whole process tree) on timeout (2 minutes by default) or cancel.
 *
 * On Linux, when no `credential.helper` is configured, it adds
 * `-c credential.helper=store` so a password typed once is remembered in
 * `~/.git-credentials` (plain text). Windows ships Git Credential Manager.
 *
 * @threadsafe Commands that touch the index run one at a time across the whole editor.
 * @ingroup editor_git
 * @see GitService, GitAskpass
 */
public static class GitRunner {
	private static readonly SemaphoreSlim s_indexGate = new(1, 1);

	private static readonly Lazy<bool> s_needsCredentialHelper = new(() => {
		if (OperatingSystem.IsWindows()) return false;
		try {
			var psi = new ProcessStartInfo("git") {
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			psi.ArgumentList.Add("config");
			psi.ArgumentList.Add("--get-all");
			psi.ArgumentList.Add("credential.helper");
			using var process = Process.Start(psi);
			if (process is null) return false;
			var output = process.StandardOutput.ReadToEnd();
			process.WaitForExit(5000);
			return string.IsNullOrWhiteSpace(output);
		} catch {
			return false;
		}
	});

	/**
	 * @brief Runs git and collects its output, never throws for git failures; they come back as a GitResult
	 *
	 * @code
	 * var r = await GitRunner.RunAsync(repo, ["rev-parse", "HEAD"], touchesIndex: false);
	 * if (r.Ok) Log.Info(r.Output.Trim());
	 * @endcode
	 *
	 * @param workingDirectory  Folder to run in
	 * @param args              Arguments, passed without shell quoting
	 * @param stdin             Text to write to stdin (UTF-8, no BOM), or null
	 * @param touchesIndex      Wait for the index gate first, pass false for read-only or network commands
	 * @param timeout           Kill after this long; 2 minutes when null
	 * @param ct                Cancels and kills the process
	 * @return Exit code and output; -1 with "git timed out", "canceled" or the start error otherwise
	 */
	public static async Task<GitResult> RunAsync(
		string workingDirectory,
		IEnumerable<string> args,
		string? stdin = null,
		bool touchesIndex = true,
		TimeSpan? timeout = null,
		CancellationToken ct = default) {
		if (touchesIndex) await s_indexGate.WaitAsync(ct).ConfigureAwait(false);
		try {
			return await RunCore(workingDirectory, args, stdin, timeout ?? TimeSpan.FromMinutes(2), ct)
				.ConfigureAwait(false);
		} finally {
			if (touchesIndex) s_indexGate.Release();
		}
	}

	/**
	 * @brief Starts the process, feeds stdin, reads both streams and waits, with the askpass hook around it
	 * @param workingDirectory  Folder to run in
	 * @param args              Arguments
	 * @param stdin             Stdin text or null
	 * @param timeout           Timeout
	 * @param ct                Cancellation
	 * @return The result
	 */
	private static async Task<GitResult> RunCore(string workingDirectory, IEnumerable<string> args, string? stdin,
		TimeSpan timeout, CancellationToken ct) {
		// Phases: build the start info (env vars that stop terminal prompts),
		// register an askpass session for this run, start git, write stdin and
		// close it, read stdout and stderr concurrently (reading one after the
		// other can deadlock when git fills the other pipe), then wait. A
		// timeout or cancel kills the whole tree, since git spawns helpers
		// like git-lfs and ssh.
		var psi = new ProcessStartInfo {
			FileName = "git",
			WorkingDirectory = workingDirectory,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			RedirectStandardInput = stdin is not null,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8
		};
		// only valid when stdin is redirected
		if (stdin is not null) psi.StandardInputEncoding = new UTF8Encoding(false);
		// windows does have a GCR tho
		if (s_needsCredentialHelper.Value) {
			psi.ArgumentList.Add("-c");
			psi.ArgumentList.Add("credential.helper=store");
		}

		foreach (var arg in args) psi.ArgumentList.Add(arg);

		// credential prompts go through askpass never a terminal
		psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
		psi.Environment["GCM_INTERACTIVE"] = "never";
		psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
		psi.Environment["GIT_LFS_FORCE_PROGRESS"] = "0";

		using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		cts.CancelAfter(timeout);
		var askpass = GitAskpass.BeginRun(psi, cts, timeout);
		try {
			Process process;
			try {
				process = Process.Start(psi) ?? throw new InvalidOperationException("git did not start");
			} catch (Exception e) {
				return new GitResult(-1, "", e.Message);
			}

			using (process) {
				try {
					if (stdin is not null) {
						await process.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
						process.StandardInput.Close();
					}

					var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
					var stderr = process.StandardError.ReadToEndAsync(cts.Token);
					await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
					return new GitResult(process.ExitCode, await stdout.ConfigureAwait(false),
						await stderr.ConfigureAwait(false));
				} catch (OperationCanceledException) {
					try {
						process.Kill(true);
					} catch {
						// already gone
					}

					return new GitResult(-1, "", ct.IsCancellationRequested ? "cancelled" : "git timed out");
				} catch (Exception e) {
					return new GitResult(-1, "", e.Message);
				}
			}
		} finally {
			GitAskpass.EndRun(askpass);
		}
	}
}
