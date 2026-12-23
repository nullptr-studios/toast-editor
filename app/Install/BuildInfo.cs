/**
 * @file BuildInfo.cs
 * @author Xein
 * @date 10 Nov 2026
 * @brief Install layout and release name of the running editor
 * @ingroup editor_start
 */

// BuildInfo.cs

using System;
using System.Globalization;
using System.IO;

namespace editor.Install;

/**
 * @brief Facts about the installed editor: where it lives, which release it is, where updates come from
 *
 * The installer lays things out as `<root>/editor/editor(.exe)` next to
 * `<root>/version.txt` and the native extension's sources (`editor.toast`, `src/`...),
 * and everything here is worked out from that layout relative to the running executable.
 *
 * Editor releases are named after animals (`red-panda`) and have nothing to do
 * with engine versions, which belong to the SDKs (see SdkManager).
 *
 * @ingroup editor_start
 */
public static class BuildInfo {
	public static string InstallRoot { get; } =
		Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));

	public static string ToastPath { get; } =
		Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "toast_engine"));

	/**
	 * @brief `sdk/editor` next to the editor binary: the editor SDK (headers in `include/`), or null if it's missing
	 *
	 * ShellIntegration exports it as `TOAST_EDITOR_SDK`, so extensions that talk to the
	 * editor (a renderer's viewport, editor tools) find the headers without any setup.
	 */
	public static string? EditorSdk { get; } =
		Directory.Exists(Path.Combine(AppContext.BaseDirectory, "sdk", "editor", "include"))
			? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "sdk", "editor"))
			: null;

	public static string EditorExe => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "editor");

	/**
	 * @brief Release name read from `<root>/version.txt` at startup, for example `red-panda`, or null
	 *
	 * Dev builds run from the build folder have no `version.txt`, so this is
	 * null there and Updater skips the update check.
	 */
	public static string? ReleaseName { get; } = ReadReleaseName();

	public static string EditorRepo =>
		Environment.GetEnvironmentVariable("TOAST_EDITOR_UPDATE_REPO") is { Length: > 0 } r ? r : "nullptr-studios/toast-editor";

	public static string SdkRepo =>
		Environment.GetEnvironmentVariable("TOAST_UPDATE_REPO") is { Length: > 0 } r ? r : "nullptr-studios/toast-engine";

	/**
	 * @brief Turns a release name into something to show, `red-panda-2` becomes `Red Panda 2`
	 * @param name  Release name
	 * @return Display name
	 */
	public static string DisplayName(string name) =>
		CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.Replace('-', ' '));

	/**
	 * @brief Reads `version.txt`
	 * @return The release name, or null if the file is missing, unreadable or empty
	 */
	private static string? ReadReleaseName() {
		try {
			var file = Path.Combine(InstallRoot, "version.txt");
			if (!File.Exists(file)) return null;
			return File.ReadAllText(file).Trim() is { Length: > 0 } name ? name : null;
		} catch {
			return null;
		}
	}
}
