/**
 * @file RecycleBin.cs
 * @author Xein
 * @date 18 Dec 2026
 * @brief Moves files to the operating system's recycle bin (trash) instead of deleting them
 * @ingroup editor_git
 */

using System;
using System.IO;

namespace editor.Git;

/**
 * @brief Sends files to the recycle bin, so a discard in the commit window can be undone from the desktop
 *
 * Windows uses the shell's recycle bin through Microsoft.VisualBasic's FileSystem, which ships with .NET.
 * Linux follows the freedesktop.org trash spec: the file goes to `$XDG_DATA_HOME/Trash/files` with a
 * `.trashinfo` next to it in `Trash/info`, which is what file managers read to offer "Restore". macOS moves
 * it to `~/.Trash`. If none of that works the file is deleted, and the caller hears about it through the
 * return value so it can say so.
 *
 * @ingroup editor_git
 */
public static class RecycleBin {
	/**
	 * @brief Moves a file to the recycle bin
	 * @param path  Absolute path of an existing file
	 * @return True when it went to the bin, false when it had to be deleted outright
	 */
	public static bool Send(string path) {
		File.SetAttributes(path, FileAttributes.Normal);
		try {
			if (OperatingSystem.IsWindows()) {
				Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
					path,
					Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
					Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
				return true;
			}
			if (OperatingSystem.IsMacOS()) {
				var trash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
				Directory.CreateDirectory(trash);
				File.Move(path, FreeName(trash, Path.GetFileName(path)));
				return true;
			}
			return SendFreedesktop(path);
		} catch {
			// the bin refused (another volume, no permission): fall through to a plain delete
		}
		File.Delete(path);
		return false;
	}

	/**
	 * @brief The freedesktop.org trash: move into `Trash/files`, write `Trash/info/<name>.trashinfo`
	 * @param path  Absolute path
	 * @return True when moved
	 */
	private static bool SendFreedesktop(string path) {
		var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
		if (string.IsNullOrEmpty(data)) data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
		var files = Path.Combine(data, "Trash", "files");
		var info = Path.Combine(data, "Trash", "info");
		Directory.CreateDirectory(files);
		Directory.CreateDirectory(info);

		var target = FreeName(files, Path.GetFileName(path));
		var name = Path.GetFileName(target);
		// the info file goes first: a file in files/ without one is invisible to file managers
		File.WriteAllText(Path.Combine(info, name + ".trashinfo"),
			$"[Trash Info]\nPath={Uri.EscapeDataString(path).Replace("%2F", "/")}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n");
		File.Move(path, target);
		return true;
	}

	/**
	 * @brief Picks a file name in a folder that isn't taken yet: `name`, then `name.2`, `name.3`...
	 * @param folder  Folder
	 * @param name    Wanted name
	 * @return Full path
	 */
	private static string FreeName(string folder, string name) {
		var candidate = Path.Combine(folder, name);
		for (var i = 2; File.Exists(candidate) || Directory.Exists(candidate); i++)
			candidate = Path.Combine(folder, $"{name}.{i}");
		return candidate;
	}
}
