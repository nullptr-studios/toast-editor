/**
 * @file ProjectList.cs
 * @author Xein
 * @date 28 May 2026
 * @brief The recent projects list shown in the start window, stored as `project_list.json`
 * @ingroup editor_start
 */

using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using editor.Install;
using Tomlyn;
using Tomlyn.Model;

namespace editor.StartWindow;

/**
 * @brief One row of the recent projects list
 *
 * Everything is a display string, taken from the `.toast` manifest when the
 * project was last opened. Rows compare by value, which is how the list finds
 * them to remove.
 *
 * @ingroup editor_start
 */
public record struct ProjectListItem {
	public string Title { get; set; }
	public string Path { get; set; }
	public string Date { get; set; }
	public string Version { get; set; }
	public string ThumbnailPath { get; set; }
}

/**
 * @brief Recently opened projects, newest first, persisted to `project_list.json` in AppPaths.EngineDir
 *
 * Projects get added (or moved to the top) when they're opened, by Upsert().
 * Removing a row only forgets it; nothing on disk is touched. Thumbnails are
 * looked up again on every load, so adding a `thumbnail.png` to a project
 * shows up next time the start window opens.
 *
 * @mainthread
 * @ingroup editor_start
 */
public class ProjectList {
	private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

	private static readonly string m_dir = AppPaths.EngineDir;

	private static readonly string m_path = Path.Combine(m_dir, "project_list.json");

	private static void MigrateLegacyList() {
		var legacy = Path.Combine(AppPaths.LegacyEngineDir, "project_list.json");
		if (File.Exists(m_path) || !File.Exists(legacy)) return;
		try {
			File.Move(legacy, m_path);
		} catch {
		}
	}

	[JsonConstructor]
	private ProjectList() { }

	public ObservableCollection<ProjectListItem> Projects { get; set; } = [];

	/**
	 * @brief Loads the list from disk, refreshes thumbnails and sorts by date
	 *
	 * Creates the state folder if needed and migrates the legacy list. A
	 * missing or truncated file gives an empty list instead of an error.
	 *
	 * @return The loaded list
	 */
	public static ProjectList LoadList() {
		if (!Directory.Exists(m_dir)) Directory.CreateDirectory(m_dir);
		MigrateLegacyList();

		var loaded = File.Exists(m_path) ? LoadFromJson() : new ProjectList();

		var refreshed = loaded.Projects.Select(p => p with { ThumbnailPath = FindThumbnail(p.Path) });

		var sorted = refreshed.OrderByDescending(p => {
			if (DateTime.TryParseExact(p.Date, "dd MMM yyyy HH:mm", null, DateTimeStyles.None, out var parsedDate))
				return parsedDate;
			return DateTime.MinValue;
		}).ToList();

		loaded.Projects = new ObservableCollection<ProjectListItem>(sorted);
		return loaded;
	}

	public void SaveList() {
		using var stream = File.Create(m_path);
		JsonSerializer.Serialize(stream, this, JsonOptions);
	}

	/**
	 * @brief Re-reads a project's manifest and puts it at the top of the list with today's date
	 *
	 * An existing row with the same path is replaced. Doesn't save; call SaveList().
	 *
	 * @param toastPath  Path of the `.toast` file, compared as an exact string
	 * @return The new row
	 */
	public ProjectListItem Upsert(string toastPath) {
		var item = ReadFromToastFile(toastPath);

		for (var i = 0; i < Projects.Count; i++)
			if (Projects[i].Path == toastPath) {
				Projects.RemoveAt(i);
				break;
			}

		Projects.Insert(0, item);
		return item;
	}

	/**
	 * @brief Deserializes `project_list.json`
	 * @return The list, or an empty one if the JSON is broken
	 */
	private static ProjectList LoadFromJson() {
		// a list cut short by a killed save must not block startup
		try {
			using var stream = File.OpenRead(m_path);
			return JsonSerializer.Deserialize<ProjectList>(stream, JsonOptions) ?? new ProjectList();
		} catch (JsonException) {
			return new ProjectList();
		}
	}

	/**
	 * @brief Builds a row from a `.toast` manifest (TOML), stamped with the current time
	 * @param toastPath  Manifest path
	 * @return The row; if the TOML can't be read, the title falls back to the file name and the version is empty
	 */
	private static ProjectListItem ReadFromToastFile(string toastPath) {
		var thumbnail = FindThumbnail(toastPath);
		var date = DateTime.Now.ToString("dd MMM yyyy HH:mm");

		try {
			var projectContent = File.ReadAllText(toastPath);
			var projectData = TomlSerializer.Deserialize<TomlTable>(projectContent);

			return new ProjectListItem {
				Title = projectData?["name"].ToString() ?? "Untitled Project",
				Path = toastPath,
				Date = date,
				Version = ReadVersion(projectData),
				ThumbnailPath = thumbnail
			};
		} catch {
			return new ProjectListItem {
				Title = Path.GetFileNameWithoutExtension(toastPath),
				Path = toastPath,
				Date = date,
				Version = "",
				ThumbnailPath = thumbnail
			};
		}
	}

	/**
	 * @brief Looks for `thumbnail.png` next to the manifest
	 * @param toastPath  Manifest path
	 * @return The thumbnail path, or empty
	 */
	private static string FindThumbnail(string toastPath) {
		var path = Path.Combine(Path.GetDirectoryName(toastPath) ?? "", "thumbnail.png");
		return File.Exists(path) ? path : "";
	}

	/**
	 * @brief Formats the manifest's `version` key
	 * @param data  Parsed manifest
	 * @return `v1.2.3` for an array, the raw value for anything else, `v0.0.?` if absent
	 */
	private static string ReadVersion(TomlTable? data) {
		// TryGetValue, not the indexer: TomlTable throws on a missing key
		if (data is null || !data.TryGetValue("version", out var version)) return "v0.0.?";
		if (version is TomlArray table) return $"v{string.Join(".", table)}";
		return version?.ToString() ?? "v0.0.?";
	}
}
