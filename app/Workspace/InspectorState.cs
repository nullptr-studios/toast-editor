/**
 * @file InspectorState.cs
 * @author Xein
 * @date 25 Jun 2026
 * @brief Per-node inspector UI state: which cards are collapsed and a few remembered numbers
 * @ingroup editor_workspace
 */

using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using editor.Assets;

namespace editor.Workspace;

/**
 * @brief Inspector state for one node, stored at `cache://tools/inspector/<node uid>.json`
 *
 * The file is a flat JSON object. Boolean values are collapsed flags for class cards, groups and
 * subgroups; integer values are things like how many rows a physics-layer grid shows. Both live in the
 * same object, told apart by JSON type. Every change writes the file.
 * @mainthread
 * @ingroup editor_workspace
 */
public sealed class InspectorState {
	private readonly Dictionary<string, bool> m_collapsed;
	private readonly Dictionary<string, int> m_numbers;
	private readonly string? m_path;

	/**
	 * @brief Wraps loaded data
	 * @param path      Backing file or null
	 * @param collapsed Collapsed flags
	 * @param numbers   Integers
	 */
	private InspectorState(string? path, Dictionary<string, bool> collapsed, Dictionary<string, int> numbers) {
		m_path = path;
		m_collapsed = collapsed;
		m_numbers = numbers;
	}

	/**
	 * @brief Loads the state for a node; a corrupt file gives defaults
	 * @param uid Node uid
	 * @return The state
	 */
	public static InspectorState Load(string uid) {
		var path = ProjectContext.Resolve($"cache://tools/inspector/{uid}.json");
		var collapsed = new Dictionary<string, bool>();
		var numbers = new Dictionary<string, int>();
		try {
			if (File.Exists(path)) {
				var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path));
				foreach (var (key, value) in data ?? []) {
					if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) collapsed[key] = value.GetBoolean();
					else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) numbers[key] = number;
				}
			}
		} catch {
			// corrupt cache -> fall back to defaults
		}

		return new InspectorState(path, collapsed, numbers);
	}

	public static InspectorState CreateTransient() {
		return new InspectorState(null, new Dictionary<string, bool>(), new Dictionary<string, int>());
	}

	/**
	 * @brief Returns whether a card or group is collapsed
	 * @param key              Card or group key
	 * @param defaultCollapsed Answer when nothing is stored
	 * @return True if collapsed
	 */
	public bool Get(string key, bool defaultCollapsed) {
		return m_collapsed.TryGetValue(key, out var v) ? v : defaultCollapsed;
	}

	/**
	 * @brief Stores a collapsed flag and saves
	 * @param key       Card or group key
	 * @param collapsed New state
	 */
	public void Set(string key, bool collapsed) {
		m_collapsed[key] = collapsed;
		Save();
	}

	/**
	 * @brief Returns a remembered integer
	 * @param key      Key
	 * @param fallback Value when nothing is stored
	 * @return Stored value or @p fallback
	 */
	public int GetInt(string key, int fallback) {
		return m_numbers.TryGetValue(key, out var v) ? v : fallback;
	}

	/**
	 * @brief Stores an integer and saves
	 * @param key   Key
	 * @param value Value
	 */
	public void SetInt(string key, int value) {
		m_numbers[key] = value;
		Save();
	}

	private void Save() {
		if (m_path is null) return;
		try {
			var all = new Dictionary<string, object>();
			foreach (var (key, value) in m_collapsed) all[key] = value;
			foreach (var (key, value) in m_numbers) all[key] = value;
			Directory.CreateDirectory(Path.GetDirectoryName(m_path)!);
			File.WriteAllText(m_path, JsonSerializer.Serialize(all));
		} catch {
			// best-effort persistence; ignore IO errors
		}
	}
}
