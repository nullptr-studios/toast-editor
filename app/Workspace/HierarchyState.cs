/**
 * @file HierarchyState.cs
 * @author Xein
 * @date 25 Jun 2026
 * @brief Remembers which hierarchy nodes the user collapsed, per node file
 * @ingroup editor_workspace
 */

using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using editor.Assets;

namespace editor.Workspace;

/**
 * @brief Collapsed-node set for one workspace, stored at `cache://tools/hierarchy/<key>.json`
 *
 * Only collapsed entries are written (`{ "<node uid>": true }`), so a node missing from the file is
 * expanded unless the caller's default says otherwise. Every Set() writes the file straight away.
 * @mainthread
 * @ingroup editor_workspace
 */
public sealed class HierarchyState {
	public const string RootKey = "__root__";

	private readonly Dictionary<string, bool> m_collapsed;
	private readonly string m_path;

	/**
	 * @brief Wraps loaded data
	 * @param path      Backing file
	 * @param collapsed Loaded entries
	 */
	private HierarchyState(string path, Dictionary<string, bool> collapsed) {
		m_path = path;
		m_collapsed = collapsed;
	}

	/**
	 * @brief Loads the state for a workspace; missing or corrupt files give an empty state
	 * @param key Usually the file's asset uid
	 * @return The state, never null
	 */
	public static HierarchyState Load(string key) {
		var path = ProjectContext.Resolve($"cache://tools/hierarchy/{key}.json");
		Dictionary<string, bool>? data = null;
		try {
			if (File.Exists(path))
				data = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(path));
		} catch {
			// corrupt cache
		}

		return new HierarchyState(path, data ?? new Dictionary<string, bool>());
	}

	/**
	 * @brief Returns whether a node is collapsed
	 * @param key              Node uid, or #RootKey
	 * @param defaultCollapsed Answer when the file has no entry
	 * @return True if collapsed
	 */
	public bool Get(string key, bool defaultCollapsed) {
		return m_collapsed.TryGetValue(key, out var v) ? v : defaultCollapsed;
	}

	/**
	 * @brief Records a collapse or expand and saves
	 * @param key       Node uid, or #RootKey
	 * @param collapsed New state
	 */
	public void Set(string key, bool collapsed) {
		// only persist the collapsed entries to keep the file small
		if (collapsed) m_collapsed[key] = true;
		else m_collapsed.Remove(key);
		Save();
	}

	private void Save() {
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(m_path)!);
			File.WriteAllText(m_path, JsonSerializer.Serialize(m_collapsed));
		} catch {
			// ignore IO errors
		}
	}
}
