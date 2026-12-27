/**
 * @file ShellIntegration.cs
 * @author Xein
 * @date 09 Nov 2026
 * @brief Registers `.toast` files with the OS and exports `TOAST_EDITOR_SDK`
 * @ingroup editor_start
 */

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace editor.Install;

/**
 * @brief Hooks the editor into the desktop: `.toast` double-click and the `TOAST_EDITOR_SDK` variable
 *
 * `TOAST_EDITOR_SDK` is the editor's own `sdk/editor` folder (BuildInfo.EditorSdk). Extensions that use
 * the editor's headers (a renderer's viewport, editor tools) read it from their `xmake.lua`, so the
 * extension builds the editor starts see it, and so do terminals opened after the editor ran once.
 *
 * Program.Main runs Apply() on a background task at every start, and
 * `editor --register` runs it alone and exits (the installer calls that). It
 * only writes when something changed, so running it every launch is cheap
 * and keeps the association pointing at the editor you last started.
 *
 * On Windows it writes per-user registry keys under `HKCU\Software\Classes`.
 * On Linux it writes a shared-mime-info package, a `.desktop` file, an
 * `environment.d` entry and a marked block in `~/.profile` (plus
 * `~/.bashrc` and `~/.zshenv` if they exist). No admin rights needed on either.
 *
 * @ingroup editor_start
 */
public static class ShellIntegration {
	private const string ProgId = "ToastEngine.Project";
	private const string BlockStart = "# >>> toast-engine >>>";
	private const string BlockEnd = "# <<< toast-engine <<<";

	/**
	 * @brief Sets `TOAST_EDITOR_SDK` for this process and applies the platform integration
	 *
	 * Never throws; errors go to Trace. Safe to call from any thread, but don't
	 * run two at once (both would edit the same rc files).
	 */
	public static void Apply() {
		try {
			SetProcessEnvironment();
			if (OperatingSystem.IsWindows()) ApplyWindows();
			else if (OperatingSystem.IsLinux()) ApplyLinux();
		} catch (Exception e) {
			Trace.WriteLine($"[ShellIntegration] {e}");
		}
	}

	/**
	 * @brief Sets `TOAST_EDITOR_SDK` for this process, so every child (xmake, git) inherits them
	 *
	 * Program.Main calls this before anything can start a build; Apply() calls it too. Cheap and never throws.
	 */
	public static void SetProcessEnvironment() {
		if (BuildInfo.EditorSdk is { } sdk) Export("TOAST_EDITOR_SDK", sdk);
	}

	/**
	 * @brief Sets a process variable where native code sees it too
	 *
	 * The engine starts xmake itself. On Windows .NET writes the real process environment, but on
	 * Unix it keeps its own copy, so the libc environment the engine passes on needs a setenv() as well.
	 *
	 * @param name   Variable name
	 * @param value  Value
	 */
	public static void Export(string name, string value) {
		Environment.SetEnvironmentVariable(name, value);
		try {
			// the engine reads them with getenv
			// the C runtime keeps its own copy
			if (OperatingSystem.IsWindows()) _wputenv_s(name, value);
			else setenv(name, value, 1);
		} catch (Exception e) {
			Trace.WriteLine($"[ShellIntegration] setenv {name}: {e.Message}");
		}
	}

	[DllImport("ucrtbase.dll", CharSet = CharSet.Unicode)]
	private static extern int _wputenv_s(string name, string value);

	/**
	 * @brief libc `setenv`
	 * @param name       Variable
	 * @param value      Value
	 * @param overwrite  Non-zero replaces an existing value
	 * @return 0 on success
	 */
	[DllImport("libc", SetLastError = true)]
	private static extern int setenv(string name, string value, int overwrite);

	/**
	 * @brief Win32 `SHChangeNotify`, tells Explorer that file associations changed
	 * @param eventId  `SHCNE_ASSOCCHANGED`
	 * @param flags    `SHCNF_IDLIST` (0)
	 * @param item1    Unused
	 * @param item2    Unused
	 */
	[DllImport("shell32.dll")]
	private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

	/**
	 * @brief Writes `TOAST_EDITOR_SDK` to the user environment and the `.toast` association to HKCU
	 *
	 * The association opens files with `"<editor.exe>" "%1"` and uses the
	 * document icon in `Resources/toast_file.ico`, or the editor's own if that file is missing.
	 * Explorer is only notified when a key really changed.
	 */
	private static void ApplyWindows() {
		if (!OperatingSystem.IsWindows()) return;

		// writes HKCU environment
		if (BuildInfo.EditorSdk is { } editorSdk
		    && Environment.GetEnvironmentVariable("TOAST_EDITOR_SDK", EnvironmentVariableTarget.User) != editorSdk)
			Environment.SetEnvironmentVariable("TOAST_EDITOR_SDK", editorSdk, EnvironmentVariableTarget.User);

		var exe = BuildInfo.EditorExe;
		var fileIcon = Path.Combine(AppContext.BaseDirectory, "Resources", "toast_file.ico");
		var icon = File.Exists(fileIcon) ? $"\"{fileIcon}\"" : $"\"{exe}\",0";
		var changed = false;
		changed |= SetDefault(@"Software\Classes\.toast", ProgId);
		changed |= SetDefault($@"Software\Classes\{ProgId}", "Toast Engine Project");
		changed |= SetDefault($@"Software\Classes\{ProgId}\DefaultIcon", icon);
		changed |= SetDefault($@"Software\Classes\{ProgId}\shell\open\command", $"\"{exe}\" \"%1\"");

		// SHCNE_ASSOCCHANGED, SHCNF_IDLIST
		if (changed) SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
	}

	/**
	 * @brief Sets a key's default value under HKCU, creating the key if needed
	 * @param subKey  Path below `HKEY_CURRENT_USER`
	 * @param value   Value to store
	 * @return True if it wrote something, false if the value was already there
	 */
	private static bool SetDefault(string subKey, string value) {
		if (!OperatingSystem.IsWindows()) return false;
		using var key = Registry.CurrentUser.CreateSubKey(subKey);
		if (key.GetValue(null) as string == value) return false;
		key.SetValue(null, value);
		return true;
	}

	/**
	 * @brief Writes the environment entries, the MIME type `application/x-toast-project` and `toast-engine.desktop`
	 *
	 * Runs `update-mime-database`, `update-desktop-database` and `xdg-mime`
	 * when their files changed. If those tools aren't installed, the calls fail
	 * silently and the association only appears after the desktop rescans.
	 */
	private static void ApplyLinux() {
		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c
			? c : Path.Combine(home, ".config");
		var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } d
			? d : Path.Combine(home, ".local", "share");

		// TOAST_EDITOR_SDK goes to two places because Linux has no single per-user
		// environment store: environment.d covers graphical sessions started by
		// systemd, the rc block covers login shells and terminals. .profile is
		// always written; .bashrc and .zshenv only if the user already has them,
		// so we don't create rc files for shells they don't use.
		// systemd user sessions
		var editorSdk = BuildInfo.EditorSdk;
		var envd = editorSdk is null ? "" : $"TOAST_EDITOR_SDK={editorSdk}\n";
		WriteIfChanged(Path.Combine(configHome, "environment.d", "50-toast-engine.conf"), envd);

		var block = $"{BlockStart}\n"
		            + (editorSdk is null ? "" : $"export TOAST_EDITOR_SDK=\"{editorSdk}\"\n") + BlockEnd + "\n";
		foreach (var rc in new[] { ".profile", ".bashrc", ".zshenv" }) {
			var path = Path.Combine(home, rc);
			if (rc != ".profile" && !File.Exists(path)) continue;
			ReplaceBlock(path, block);
		}

		InstallIcon(dataHome, "editor.png", "apps", "toast-engine");
		InstallIcon(dataHome, "toast_file.png", "mimetypes", "application-x-toast-project");

		// .toast
		// File association is a MIME type (glob *.toast) plus a .desktop entry
		// that claims it. The cache rebuild tools only run when a file actually
		// changed, which keeps normal launches free of process spawns.
		var exe = BuildInfo.EditorExe;
		var mimeChanged = WriteIfChanged(Path.Combine(dataHome, "mime", "packages", "toast-engine.xml"),
			"""
			<?xml version="1.0" encoding="UTF-8"?>
			<mime-info xmlns="http://www.freedesktop.org/standards/shared-mime-info">
			  <mime-type type="application/x-toast-project">
			    <comment>Toast Engine Project</comment>
			    <glob pattern="*.toast"/>
			  </mime-type>
			</mime-info>
			""" + "\n");

		var desktopChanged = WriteIfChanged(Path.Combine(dataHome, "applications", "toast-engine.desktop"),
			$"[Desktop Entry]\nType=Application\nName=Toast Engine\nExec=\"{exe}\" %f\nIcon=toast-engine\n" +
			"MimeType=application/x-toast-project;\nCategories=Development;\nTerminal=false\n");

		if (mimeChanged) Run("update-mime-database", $"\"{Path.Combine(dataHome, "mime")}\"");
		if (desktopChanged) {
			Run("update-desktop-database", $"\"{Path.Combine(dataHome, "applications")}\"");
			Run("xdg-mime", "default toast-engine.desktop application/x-toast-project");
		}
	}

	private static void InstallIcon(string dataHome, string file, string context, string name) {
		var source = Path.Combine(AppContext.BaseDirectory, "Resources", file);
		if (!File.Exists(source)) return;

		var theme = Path.Combine(dataHome, "icons", "hicolor");
		var target = Path.Combine(theme, "256x256", context, name + ".png");
		var bytes = File.ReadAllBytes(source);
		if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) return;

		Directory.CreateDirectory(Path.GetDirectoryName(target)!);
		File.WriteAllBytes(target, bytes);S
		Directory.SetLastWriteTimeUtc(theme, DateTime.UtcNow);
	}

	/**
	 * @brief Writes a UTF-8 file (no BOM) unless it already has exactly this content
	 * @param path     File to write; parent folders are created
	 * @param content  Full file text
	 * @return True if the file was written
	 */
	private static bool WriteIfChanged(string path, string content) {
		if (File.Exists(path) && File.ReadAllText(path) == content) return false;
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, content, new UTF8Encoding(false));
		return true;
	}

	/**
	 * @brief Replaces our marked block in a shell rc file, or appends it
	 *
	 * Only the first BlockStart..BlockEnd pair is replaced. Anything you add
	 * between the markers is lost on the next launch.
	 *
	 * @param path   rc file; created if missing
	 * @param block  New block, markers included
	 */
	private static void ReplaceBlock(string path, string block) {
		var text = File.Exists(path) ? File.ReadAllText(path) : "";
		var pattern = new Regex($@"{Regex.Escape(BlockStart)}.*?{Regex.Escape(BlockEnd)}\r?\n?", RegexOptions.Singleline);
		var updated = pattern.IsMatch(text)
			? pattern.Replace(text, block.Replace("$", "$$"), 1)
			: text + (text.Length == 0 || text.EndsWith('\n') ? "" : "\n") + block;
		if (updated != text) File.WriteAllText(path, updated, new UTF8Encoding(false));
	}

	/**
	 * @brief Runs a helper tool and waits up to 5 seconds, every failure is ignored
	 * @param file  Executable name, looked up on PATH
	 * @param args  Command line arguments
	 */
	private static void Run(string file, string args) {
		try {
			using var p = Process.Start(new ProcessStartInfo(file, args) {
				UseShellExecute = false, CreateNoWindow = true,
				RedirectStandardOutput = true, RedirectStandardError = true
			});
			p?.WaitForExit(5000);
		} catch {
		}
	}
}
