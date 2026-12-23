/**
 * @file LabelWidthState.cs
 * @author Xein
 * @date 10 Nov 2026
 * @brief Remembers how wide the user dragged the label column in inspector-style property grids
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using editor.Assets;

namespace editor.Workspace;

/**
 * @brief Label column widths keyed by grid, stored as JSON
 *
 * The project-wide store lives at `cache://tools/label_widths.json` and is a flat
 * `{ "key": width }` object. Writes go through a temp file and a rename, so a crash mid-write can't leave
 * half a file. IO errors are swallowed: losing a column width isn't worth a dialog.
 * @mainthread
 * @ingroup editor_workspace
 */
public sealed class LabelWidthState {
	private readonly string m_path;
	private readonly Dictionary<string, double> m_widths;
	private static LabelWidthState? s_project;
	/**
	 * @brief Wraps already-loaded widths
	 * @param path   Backing file
	 * @param widths Loaded widths
	 */
	private LabelWidthState(string path, Dictionary<string, double> widths) { m_path = path; m_widths = widths; }
	/**
	 * @brief Reads widths from @p path; a missing or corrupt file gives an empty store
	 * @param path Absolute path of the JSON file
	 * @return The store, never null
	 */
	public static LabelWidthState Load(string path) {
		try {
			return new LabelWidthState(path, File.Exists(path)
				? JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(path)) ?? [] : []);
		} catch { return new LabelWidthState(path, []); }
	}
	/**
	 * @brief Returns the store for the open project, or null before a project is loaded
	 * @return Shared instance; don't cache it across project switches
	 */
	public static LabelWidthState? ForProject() {
		if (!ProjectContext.IsInitialized) return null;
		var path = ProjectContext.Resolve("cache://tools/label_widths.json");
		if (s_project?.m_path != path) s_project = Load(path);
		return s_project;
	}
	/**
	 * @brief Returns the stored width, ignoring negative or non-finite values from a hand-edited file
	 * @param key Grid key
	 * @return Width in pixels, or null if none is stored
	 */
	public double? Get(string key) => m_widths.TryGetValue(key, out var width) && double.IsFinite(width) && width >= 0 ? width : null;
	/**
	 * @brief Stores a width and writes the whole file at once, invalid widths are ignored
	 * @param key   Grid key
	 * @param width Width in pixels
	 */
	public void Set(string key, double width) {
		if (!double.IsFinite(width) || width < 0) return;
		m_widths[key] = width;
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(m_path)!);
			var temp = m_path + ".tmp." + Guid.NewGuid().ToString("N");
			File.WriteAllText(temp, JsonSerializer.Serialize(m_widths));
			File.Move(temp, m_path, true);
		} catch { }
	}
}
