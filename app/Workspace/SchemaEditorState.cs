/**
 * @file SchemaEditorState.cs
 * @author Xein
 * @date 29 Sep 2026
 * @brief Persisted UI state of the schema editor (advanced view, last tab)
 * @ingroup editor_workspace
 */

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using editor.Assets;

namespace editor.Workspace;

/**
 * @brief Schema editor preferences, stored in `cache://tools/schema_editor.json`
 *
 * A file with any version other than 1, or one that doesn't parse, is replaced by defaults.
 * @mainthread
 * @ingroup editor_workspace
 */
public sealed class SchemaEditorState {
	[JsonPropertyName("version")] public int Version { get; set; } = 1;
	[JsonPropertyName("advancedView")] public bool AdvancedView { get; set; }
	[JsonPropertyName("selectedTab")] public string SelectedTab { get; set; } = "fields";

	private static SchemaEditorState? s_instance;

	/**
	 * @brief Returns the cached state, loading it from the project cache on first use
	 * @return The shared instance; never null
	 */
	public static SchemaEditorState Load() {
		if (s_instance != null) return s_instance;

		SchemaEditorState? data = null;
		try {
			var path = ProjectContext.Resolve("cache://tools/schema_editor.json");
			if (File.Exists(path))
				data = JsonSerializer.Deserialize<SchemaEditorState>(File.ReadAllText(path));
		} catch {
			// corrupt cache -> fall back to defaults
		}

		s_instance = data is { Version: 1 } ? data : new SchemaEditorState();
		return s_instance;
	}

	public static void Reset() {
		s_instance = null;
	}

	public void Save() {
		try {
			var path = ProjectContext.Resolve("cache://tools/schema_editor.json");
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			var temp = path + ".tmp." + System.Guid.NewGuid().ToString("N");
			File.WriteAllText(temp, JsonSerializer.Serialize(this));
			File.Move(temp, path, true);
		} catch {
			// just give up bro
		}
	}
}
