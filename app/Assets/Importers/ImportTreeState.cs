/**
 * @file ImportTreeState.cs
 * @author Xein
 * @date 29 Jun 2026
 * @brief Remembers checkboxes and collapsed folders of the import window between sessions
 * @ingroup editor_assets
 */

using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace editor.Assets.Importers;

/**
 * @brief Flat key/value store in `cache://import_tree_state.json`
 *
 * Keys are `file:<path>` (checked), `collapsed:<path>` (folder collapsed)
 * and `card:<importer name>` (settings card collapsed). Every Set writes the
 * whole file; failures to read or write are ignored.
 *
 * @ingroup editor_assets
 * @mainthread
 */
public class ImportTreeState {
	private static readonly JsonSerializerOptions s_pretty = new() { WriteIndented = true };

	private readonly JsonObject m_data;
	private readonly string m_path;

	/**
	 * @brief Wraps loaded data
	 * @param path  File path
	 * @param data  Values
	 */
	private ImportTreeState(string path, JsonObject data) {
		m_path = path;
		m_data = data;
	}

	/**
	 * @brief Reads the file; a missing or corrupt file gives an empty state
	 * @return The state
	 */
	public static ImportTreeState Load() {
		var path = ProjectContext.Resolve("cache://import_tree_state.json");
		if (File.Exists(path)) {
			try {
				if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject obj)
					return new ImportTreeState(path, obj);
			} catch {
				// corrupt file
			}
		}

		return new ImportTreeState(path, new JsonObject());
	}

	/**
	 * @brief Saved checkbox of a source file
	 * @param fullPath  Source path
	 * @return Saved value, or null if never set
	 */
	public bool? GetFileSelected(string fullPath) {
		return TryGetBool("file:" + fullPath);
	}

	/**
	 * @brief Saved collapse of a folder
	 * @param fullPath  Folder path
	 * @return True when collapsed; false by default
	 */
	public bool GetFolderCollapsed(string fullPath) {
		return TryGetBool("collapsed:" + fullPath) ?? false;
	}

	/**
	 * @brief Saved collapse of a settings card
	 * @param cardName  Importer display name
	 * @return True when collapsed
	 */
	public bool GetCardCollapsed(string cardName) {
		return TryGetBool("card:" + cardName) ?? false;
	}

	/**
	 * @brief Saves a file checkbox
	 * @param fullPath  Source path
	 * @param selected  Checked
	 */
	public void SetFileSelected(string fullPath, bool selected) {
		Set("file:" + fullPath, selected);
	}

	/**
	 * @brief Saves a folder's collapse
	 * @param fullPath   Folder path
	 * @param collapsed  Collapsed
	 */
	public void SetFolderCollapsed(string fullPath, bool collapsed) {
		Set("collapsed:" + fullPath, collapsed);
	}

	/**
	 * @brief Saves a card's collapse
	 * @param cardName   Importer display name
	 * @param collapsed  Collapsed
	 */
	public void SetCardCollapsed(string cardName, bool collapsed) {
		Set("card:" + cardName, collapsed);
	}

	/**
	 * @brief Reads a bool key
	 * @param key  Full key
	 * @return Value, or null when missing or not a bool
	 */
	private bool? TryGetBool(string key) {
		if (m_data[key] is JsonValue v && v.TryGetValue<bool>(out var val))
			return val;
		return null;
	}

	/**
	 * @brief Sets a key and saves
	 * @param key    Full key
	 * @param value  Value
	 */
	private void Set(string key, bool value) {
		m_data[key] = value;
		Save();
	}

	private void Save() {
		try {
			File.WriteAllText(m_path, m_data.ToJsonString(s_pretty));
		} catch {
			// ignore write failures
		}
	}
}
