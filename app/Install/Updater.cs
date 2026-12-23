/**
 * @file Updater.cs
 * @author Xein
 * @date 09 Nov 2026
 * @brief Self-update of the whole editor install from GitHub releases
 * @ingroup editor_start
 */

using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace editor.Install;

/**
 * @brief A newer editor release and the installer asset for this platform
 *
 * @param Name         Release name, the tag, for example `red-panda`
 * @param DownloadUrl  The asset's download URL
 * @return Positional record (doxygen reads it as a constructor)
 *
 * @ingroup editor_start
 */
public sealed record UpdateInfo(string Name, string DownloadUrl);

/**
 * @brief Checks for and installs new editor releases, separate from SDK updates (see SdkManager)
 *
 * The start window calls CheckAsync() once, when it first loads. If you
 * accept, ApplyAsync() downloads the installer, starts it, and shuts the
 * editor down. On Windows the Inno Setup installer runs with `/VERYSILENT`
 * and closes the editor itself. On Linux a small shell script waits for this
 * process to exit, swaps the install folder for the new one and relaunches.
 *
 * @see @ref editor_start
 * @ingroup editor_start
 */
public static class Updater {
	private static readonly HttpClient Http = CreateClient();

	/**
	 * @brief Builds the HTTP client with the GitHub API headers
	 * @return A new client
	 */
	private static HttpClient CreateClient() {
		var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
		c.DefaultRequestHeaders.UserAgent.ParseAdd("toast-engine-editor");
		c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
		return c;
	}

	private static string AssetName =>
		OperatingSystem.IsWindows() ? "ToastEditor-setup.exe" : "toast-editor-linux-x64.tar.gz";

	/**
	 * @brief Looks at the latest GitHub release and returns it if it isn't the one running
	 *
	 * Release names have no order, so any other name counts as an update. That also
	 * means deleting a bad release sends everyone back to the one before it.
	 *
	 * Returns null for dev builds (no `version.txt`), when the latest release
	 * has no asset for this platform, and on any network error.
	 *
	 * @return The update, or null
	 */
	public static async Task<UpdateInfo?> CheckAsync() {
		var current = BuildInfo.ReleaseName;
		if (current is null) return null;

		try {
			var json = await Http.GetStringAsync($"https://api.github.com/repos/{BuildInfo.EditorRepo}/releases/latest");
			using var doc = JsonDocument.Parse(json);
			var latest = doc.RootElement.GetProperty("tag_name").GetString();
			if (string.IsNullOrEmpty(latest) || latest == current) return null;

			foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray()) {
				if (asset.GetProperty("name").GetString() == AssetName)
					return new UpdateInfo(latest, asset.GetProperty("browser_download_url").GetString()!);
			}
		} catch (Exception e) {
			Trace.WriteLine($"[Updater] check failed: {e.Message}");
		}

		return null;
	}

	/**
	 * @brief Downloads the update, starts the install and shuts the editor down
	 *
	 * Doesn't return normally in practice: once the installer is started it
	 * posts an application shutdown to the UI thread. Unsaved work isn't
	 * checked for, which is fine from the start window but would hurt anywhere else.
	 *
	 * @param info      Update from CheckAsync()
	 * @param progress  Receives 0..1 while downloading
	 * @return Task that finishes after the shutdown is posted
	 * @throws IOException on Linux if `tar` fails to extract
	 */
	public static async Task ApplyAsync(UpdateInfo info, IProgress<double>? progress = null) {
		var dir = Path.Combine(Path.GetTempPath(), "toast-editor-update");
		Directory.CreateDirectory(dir);
		var file = Path.Combine(dir, AssetName);
		await Download(info.DownloadUrl, file, progress);

		if (OperatingSystem.IsWindows()) {
			Process.Start(new ProcessStartInfo(file, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS") {
				UseShellExecute = true
			});
		} else {
			ApplyLinux(file, dir);
		}

		Dispatcher.UIThread.Post(() =>
			(Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown());
	}

	/**
	 * @brief Streams a URL to a file in 80 KiB chunks, reporting progress
	 * @param url       Source URL
	 * @param dest      Destination file, overwritten
	 * @param progress  Receives 0..1; silent if the server sends no Content-Length
	 * @return Task that finishes when the file is written
	 */
	private static async Task Download(string url, string dest, IProgress<double>? progress) {
		using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
		response.EnsureSuccessStatusCode();
		var total = response.Content.Headers.ContentLength ?? -1;

		await using var src = await response.Content.ReadAsStreamAsync();
		await using var dst = File.Create(dest);
		var buffer = new byte[81920];
		long read = 0;
		int n;
		while ((n = await src.ReadAsync(buffer)) > 0) {
			await dst.WriteAsync(buffer.AsMemory(0, n));
			read += n;
			if (total > 0) progress?.Report((double)read / total);
		}
	}

	/**
	 * @brief Extracts the tarball to `<root>.new` and starts the swap script with `setsid`
	 *
	 * The script waits for our PID to exit, moves `<root>` to `<root>.old`,
	 * moves `<root>.new` into place, deletes the old one and execs the new
	 * editor. The install folder must be writable by the user.
	 *
	 * @param tarball  Downloaded `.tar.gz`
	 * @param dir      Temp folder where `update.sh` is written
	 */
	private static void ApplyLinux(string tarball, string dir) {
		var root = BuildInfo.InstallRoot.TrimEnd('/');
		var staged = root + ".new";
		var old = root + ".old";
		if (Directory.Exists(staged)) Directory.Delete(staged, true);
		Directory.CreateDirectory(staged);

		using (var tar = Process.Start("tar", $"-xzf \"{tarball}\" -C \"{staged}\" --strip-components=1")) {
			tar!.WaitForExit();
			if (tar.ExitCode != 0) throw new IOException("Failed to extract the update");
		}

		// We can't replace our own install folder while running from it, so a
		// detached script does the swap after we exit. It polls our PID with
		// kill -0, renames old -> .old and .new -> root (each mv is a cheap rename
		// on the same filesystem), then relaunches. setsid puts it in its own
		// session so it survives the editor's shutdown. If the second mv fails
		// the install is left at <root>.old and has to be moved back by hand.
		var script = Path.Combine(dir, "update.sh");
		File.WriteAllText(script, $"""
			#!/bin/sh
			while kill -0 {Environment.ProcessId} 2>/dev/null; do sleep 0.2; done
			rm -rf "{old}"
			mv "{root}" "{old}" && mv "{staged}" "{root}" && rm -rf "{old}"
			chmod +x "{root}/editor/editor" 2>/dev/null
			exec "{root}/editor/editor"
			""".Replace("\r\n", "\n") + "\n");

		Process.Start(new ProcessStartInfo("setsid", $"sh \"{script}\"") { UseShellExecute = false });
	}
}
