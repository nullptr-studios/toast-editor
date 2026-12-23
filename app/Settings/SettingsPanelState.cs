/**
 * @file SettingsPanelState.cs
 * @author Xein
 * @date 24 Nov 2026
 * @brief Remembered layout of the settings window: size, nav width and which cards are folded
 * @ingroup editor_settings
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using editor.Assets;

namespace editor.Settings;

/**
 * @brief Per-project UI state of the settings window, kept in `cache://tools/settings_panel.json`
 *
 * That's `<project>/.toast/tools/settings_panel.json`, so it's per project
 * and per machine (the template's `.gitignore` covers `.toast`). Values are
 * clamped on load so a broken file can't open a 10-pixel window. Writes are
 * best effort and go through a temp file plus rename, so a crash mid-write
 * leaves the old file intact.
 *
 * @mainthread
 * @ingroup editor_settings
 */
public sealed class SettingsPanelState {
	private static SettingsPanelState? s_current;
	private static string s_currentPath = string.Empty;

	private string m_path = string.Empty;

	public double WindowWidth { get; set; } = 860;
	public double WindowHeight { get; set; } = 700;
	public double NavWidth { get; set; } = 190;

	/**
	 * @brief Fold states by key, such as `card:<page>/<card>`, `advanced:...` and `debug:...`
	 *
	 * Only values that differ from their default are stored, so the file stays small.
	 */
	public Dictionary<string, bool> Toggles { get; set; } = [];

	/**
	 * @brief State for the open project, loaded on first access and again when the project changes
	 *
	 * Before a project is open you get a default instance that never saves.
	 */
	public static SettingsPanelState Current {
		get {
			var path = ProjectContext.IsInitialized ? ProjectContext.Resolve("cache://tools/settings_panel.json") : string.Empty;
			if (s_current is not null && s_currentPath == path) return s_current;
			s_currentPath = path;
			s_current = Load(path);
			return s_current;
		}
	}

	/**
	 * @brief Reads and clamps the state file
	 * @param path  File path; empty for "no project"
	 * @return The loaded state, or defaults when the file is missing or unreadable
	 */
	private static SettingsPanelState Load(string path) {
		try {
			if (path.Length > 0 && File.Exists(path)) {
				var loaded = JsonSerializer.Deserialize<SettingsPanelState>(File.ReadAllText(path));
				if (loaded is not null) {
					loaded.m_path = path;
					loaded.Toggles ??= [];
					loaded.WindowWidth = Math.Clamp(loaded.WindowWidth, 600, 4000);
					loaded.WindowHeight = Math.Clamp(loaded.WindowHeight, 400, 4000);
					loaded.NavWidth = Math.Clamp(loaded.NavWidth, 120, 500);
					return loaded;
				}
			}
		} catch {
		}

		return new SettingsPanelState { m_path = path };
	}

	/**
	 * @brief Reads a fold state
	 * @param key       Toggle key
	 * @param fallback  Default when nothing is stored
	 * @return Stored value or fallback
	 */
	public bool Get(string key, bool fallback) => Toggles.TryGetValue(key, out var value) ? value : fallback;

	/**
	 * @brief Stores a fold state and saves, storing the default removes the key
	 * @param key       Toggle key
	 * @param value     New state
	 * @param fallback  The default for this key; must match what Get() is called with
	 */
	public void Set(string key, bool value, bool fallback) {
		if (value == fallback) Toggles.Remove(key);
		else Toggles[key] = value;
		Save();
	}

	public void Save() {
		if (m_path.Length == 0) return;
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(m_path)!);
			var temp = m_path + ".tmp." + Guid.NewGuid().ToString("N");
			File.WriteAllText(temp, JsonSerializer.Serialize(this));
			File.Move(temp, m_path, true);
		} catch {
			// best effort, like the other editor state
		}
	}
}
