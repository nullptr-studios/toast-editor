/**
 * @file LayoutStore.cs
 * @author Xein
 * @date 1 Aug 2026
 * @brief Reads and writes named layouts and the session layout under `cache://layouts`
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using editor.Assets;

namespace editor.Workspace;

/**
 * @brief Layout files on disk: one `<name>.json` per saved layout, plus `_session.json`
 *
 * Layouts are per project, since they live in the project cache. "Default" is built in code and never
 * written. Every call fails quietly: a corrupt or unreadable file reads as null, and the caller falls back
 * to the default layout.
 * @mainthread
 * @ingroup editor_workspace
 */
public static class LayoutStore {
	public const string DefaultName = "Default";
	private const string SessionFileName = "_session.json";

	private static readonly JsonSerializerOptions s_options = new() {
		PropertyNameCaseInsensitive = true,
		WriteIndented = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	private static string Dir => ProjectContext.Resolve("cache://layouts");

	/**
	 * @brief Returns the file path for a layout name
	 * @param name Layout name
	 * @return `<Dir>/<name>.json`
	 */
	private static string PathFor(string name) {
		return Path.Combine(Dir, name + ".json");
	}

	/**
	 * @brief Returns true for "Default" (any case) and for null or empty names
	 * @param name Name to test
	 * @return Whether it means the built-in layout
	 */
	public static bool IsBuiltin(string? name) {
		return string.IsNullOrEmpty(name) || string.Equals(name, DefaultName, StringComparison.OrdinalIgnoreCase);
	}

	/**
	 * @brief Returns true if @p name can be saved: not blank, not built in, not `_session`, and a legal file name
	 * @param name Name to test
	 * @return Whether it's usable
	 */
	public static bool IsValidName(string? name) {
		return !string.IsNullOrWhiteSpace(name)
			&& !IsBuiltin(name)
			&& name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
			&& !string.Equals(name, Path.GetFileNameWithoutExtension(SessionFileName),
				StringComparison.OrdinalIgnoreCase);
	}

	/**
	 * @brief Lists saved layout names, sorted case-insensitively, without the session file or the built-in name
	 * @return Names, empty with no project or on IO errors
	 */
	public static IReadOnlyList<string> EnumerateNames() {
		if (!ProjectContext.IsInitialized) return [];
		try {
			if (!Directory.Exists(Dir)) return [];
			return Directory.EnumerateFiles(Dir, "*.json")
				.Where(f => !string.Equals(Path.GetFileName(f), SessionFileName, StringComparison.OrdinalIgnoreCase))
				.Select(Path.GetFileNameWithoutExtension)
				.Where(n => !string.IsNullOrEmpty(n))
				// a saved file called Default would sit next to the built-in one in the Window menu
				.Where(n => !IsBuiltin(n))
				.Select(n => n!)
				.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
				.ToList();
		} catch {
			return [];
		}
	}

	/**
	 * @brief Returns true if a saved layout with this name exists
	 * @param name Layout name
	 * @return False for invalid names
	 */
	public static bool Exists(string name) {
		if (!ProjectContext.IsInitialized || !IsValidName(name)) return false;
		try {
			return File.Exists(PathFor(name));
		} catch {
			return false;
		}
	}

	/**
	 * @brief Loads a named layout
	 * @param name Layout name
	 * @return The layout, or null if invalid, missing, corrupt or a newer version
	 */
	public static LayoutFile? Load(string name) {
		if (!IsValidName(name)) return null;
		return ReadFile(PathFor(name));
	}

	/**
	 * @brief Saves a named layout; invalid names are ignored
	 * @param name Layout name
	 * @param file Layout to write
	 */
	public static void Save(string name, LayoutFile file) {
		if (!IsValidName(name)) return;
		WriteFile(PathFor(name), file);
	}

	/**
	 * @brief Deletes a named layout file, best effort
	 * @param name Layout name
	 */
	public static void Delete(string name) {
		if (!ProjectContext.IsInitialized || !IsValidName(name)) return;
		try {
			var path = PathFor(name);
			if (File.Exists(path)) File.Delete(path);
		} catch {
			// best-effort
		}
	}

	public static LayoutFile? LoadSession() {
		return ReadFile(ProjectContext.IsInitialized ? Path.Combine(Dir, SessionFileName) : "");
	}

	public static void SaveSession(LayoutFile file) {
		if (!ProjectContext.IsInitialized) return;
		WriteFile(Path.Combine(Dir, SessionFileName), file);
	}

	/**
	 * @brief Reads and parses a layout file; rejects versions above 1
	 * @param path Absolute path
	 * @return The layout, or null on any problem
	 */
	private static LayoutFile? ReadFile(string path) {
		if (!ProjectContext.IsInitialized || string.IsNullOrEmpty(path)) return null;
		try {
			if (!File.Exists(path)) return null;
			var file = JsonSerializer.Deserialize<LayoutFile>(File.ReadAllText(path), s_options);
			if (file is null || file.Version > 1) return null;
			return file;
		} catch {
			return null; // fall back to default if corrupt
		}
	}

	/**
	 * @brief Writes a layout through `<path>.tmp` and a rename, best effort
	 * @param path Absolute path
	 * @param file Layout to write
	 */
	private static void WriteFile(string path, LayoutFile file) {
		try {
			Directory.CreateDirectory(Dir);
			var temp = path + ".tmp";
			File.WriteAllText(temp, JsonSerializer.Serialize(file, s_options));
			File.Move(temp, path, true);
		} catch {
			// best-effort
		}
	}
}
