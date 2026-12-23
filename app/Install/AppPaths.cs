/**
 * @file AppPaths.cs
 * @author Xein
 * @date 20 Nov 2026
 * @brief Per-user data folders the editor writes to (project list, SDK selection)
 * @ingroup editor_start
 */

using System;
using System.IO;

namespace editor.Install;

/**
 * @brief Where the editor keeps its per-user state, outside the install folder
 *
 * On Windows that's `%APPDATA%\nullptr-studios\toast-engine`. On Linux it's
 * `$XDG_DATA_HOME/nullptr-studios/toast-engine`, falling back to
 * `~/.local/share/...` when the variable isn't set. The project list
 * (`project_list.json`), the SDK choice (`sdk.json`) and the downloaded SDKs
 * (`sdk/`) live there.
 *
 * @ingroup editor_start
 */
internal static class AppPaths {
	public static string Root => Path.Combine(DataHome, "nullptr-studios");
	public static string EngineDir => Path.Combine(Root, "toast-engine");

	/**
	 * @brief Old `%APPDATA%\ToastEngine` folder from before the rename
	 *
	 * Only ProjectList reads it, to move an old `project_list.json` across once.
	 * On Linux .NET maps ApplicationData to `~/.config`, so this is `~/.config/ToastEngine`.
	 */
	public static string LegacyEngineDir =>
		Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ToastEngine");

	private static string DataHome {
		get {
			if (OperatingSystem.IsWindows()) return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
			return Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data
				? data
				: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
		}
	}
}
