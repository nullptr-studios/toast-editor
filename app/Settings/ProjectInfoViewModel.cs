/**
 * @file ProjectInfoViewModel.cs
 * @author Xein
 * @date 24 Nov 2026
 * @brief The Project card at the top of the settings window, which edits the `.toast` manifest directly
 * @ingroup editor_settings
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using editor.Assets;
using Tomlyn;
using Tomlyn.Model;

namespace editor.Settings;

/**
 * @brief Name, version, id, author, namespace and `[Metadata]` of the open project, saved as you type
 *
 * These keys live in the project's `.toast` file, not in the engine's
 * settings registry, so this card reads and writes the TOML itself. Every
 * property change rewrites the whole file straight away (there's no Save
 * button for this card). The file is parsed and reserialized by Tomlyn on
 * each write, so expect hand formatting in the manifest to be normalized.
 *
 * The `.toast` file is the first `*.toast` found in the project folder.
 *
 * @mainthread
 * @see @ref editor_settings
 * @ingroup editor_settings
 */
public sealed partial class ProjectInfoViewModel : ObservableObject {
	private string m_path = string.Empty;
	private bool m_loading;

	[ObservableProperty] private int m_major;
	[ObservableProperty] private int m_minor;
	[ObservableProperty] private string m_name = string.Empty;
	[ObservableProperty] private int m_patch;
	[ObservableProperty] private string m_status = string.Empty;
	[ObservableProperty] private string m_id = string.Empty;
	[ObservableProperty] private string m_author = string.Empty;
	[ObservableProperty] private string m_namespace = string.Empty;
	[ObservableProperty] private string m_description = string.Empty;
	[ObservableProperty] private string m_color = string.Empty;
	[ObservableProperty] private string m_icon = string.Empty;

	public static IReadOnlyList<string> Colors { get; } = ["Red", "Orange", "Yellow", "Green", "Cyan", "Blue", "Magenta", "Beige"];

	public static IReadOnlyList<string> Icons => s_icons.Value;

	private static readonly Lazy<IReadOnlyList<string>> s_icons = new(() =>
		Enum.GetNames<Lucide.Avalonia.LucideIconKind>().Select(Kebab).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList());

	/**
	 * @brief Turns a Lucide enum name into its icon id: `Gamepad2` becomes `gamepad-2`
	 *
	 * A dash goes before each capital and before the first digit of a run of digits.
	 *
	 * @param pascal  Enum member name
	 * @return Kebab-case name
	 */
	private static string Kebab(string pascal) {
		var text = new StringBuilder(pascal.Length + 4);
		for (var i = 0; i < pascal.Length; i++) {
			var c = pascal[i];
			var boundary = i > 0 && (char.IsUpper(c) || (char.IsDigit(c) && !char.IsDigit(pascal[i - 1])));
			if (boundary) text.Append('-');
			text.Append(char.ToLowerInvariant(c));
		}

		return text.ToString();
	}

	public bool HasProject => m_path.Length > 0;

	/**
	 * @brief Reads the manifest into the properties, called when the settings window opens
	 *
	 * Missing keys load as empty strings or 0. A parse error leaves the old
	 * values and shows the message in Status.
	 */
	public void Load() {
		m_path = ProjectContext.IsInitialized
			? Directory.EnumerateFiles(ProjectContext.ProjectPath, "*.toast").FirstOrDefault() ?? string.Empty
			: string.Empty;
		OnPropertyChanged(nameof(HasProject));
		if (m_path.Length == 0) return;

		m_loading = true;
		try {
			var root = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(m_path)) ?? [];
			Name = root.TryGetValue("name", out var name) ? name?.ToString() ?? string.Empty : string.Empty;
			var version = root.TryGetValue("version", out var v) && v is TomlArray array ? array : null;
			Id = Text(root, "id");
			Author = Text(root, "author");
			Namespace = Text(root, "namespace");
			var meta = root.TryGetValue("Metadata", out var m) && m is TomlTable table ? table : null;
			Description = meta is null ? string.Empty : Text(meta, "description");
			Color = meta is null ? string.Empty : Text(meta, "color");
			Icon = meta is null ? string.Empty : Text(meta, "icon");
			Major = Component(version, 0);
			Minor = Component(version, 1);
			Patch = Component(version, 2);
		} catch (Exception e) {
			Status = $"Could not read the project file: {e.Message}";
		} finally {
			m_loading = false;
		}
	}

	/**
	 * @brief Reads a key as text
	 * @param table  TOML table
	 * @param key    Key to read
	 * @return The value's string form, or empty if it's missing
	 */
	private static string Text(TomlTable table, string key) => table.TryGetValue(key, out var v) ? v?.ToString() ?? string.Empty : string.Empty;

	/**
	 * @brief Writes a key, but doesn't add an empty one that wasn't there, so blank fields don't clutter the manifest
	 * @param table  TOML table
	 * @param key    Key to write
	 * @param value  New value
	 */
	private static void Put(TomlTable table, string key, string value) {
		if (value.Length > 0 || table.ContainsKey(key)) table[key] = value;
	}

	/**
	 * @brief Reads one element of the `version` array
	 * @param array  The array, or null
	 * @param index  0, 1 or 2
	 * @return The element clamped to 0..int.MaxValue, or 0 if it's missing or not an integer
	 */
	private static int Component(TomlArray? array, int index) {
		return array is not null && index < array.Count && array[index] is long number ? (int)Math.Clamp(number, 0, int.MaxValue) : 0;
	}

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnNameChanged(string value) => Save();

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnMajorChanged(int value) => Save();

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnMinorChanged(int value) => Save();

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnPatchChanged(int value) => Save();

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnIdChanged(string value) => Save();

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnAuthorChanged(string value) => Save();

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnNamespaceChanged(string value) => Save();

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnDescriptionChanged(string value) => Save();

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnColorChanged(string value) => Save();

	/**
	 * @brief Saves on edit
	 * @param value  New value
	 */
	partial void OnIconChanged(string value) => Save();

	/**
	 * @brief Writes every field back into the manifest
	 *
	 * Re-reads the file first so keys this card doesn't know (`databases`,
	 * `dependencies`, `[Config]`) survive. Does nothing while loading or
	 * without a project. Errors go to Status.
	 */
	private void Save() {
		if (m_loading || m_path.Length == 0) return;
		try {
			var root = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(m_path)) ?? [];
			root["name"] = Name;
			root["version"] = new TomlArray { (long)Major, (long)Minor, (long)Patch };
			Put(root, "id", Id);
			Put(root, "author", Author);
			Put(root, "namespace", Namespace);
			// Only create [Metadata] when there's something to put in it, but once
			// the table exists keep it, even if every field was cleared.
			if (Description.Length > 0 || Color.Length > 0 || Icon.Length > 0 || root.ContainsKey("Metadata")) {
				var meta = root.TryGetValue("Metadata", out var m) && m is TomlTable table ? table : [];
				Put(meta, "description", Description);
				Put(meta, "color", Color);
				Put(meta, "icon", Icon);
				root["Metadata"] = meta;
			}
			File.WriteAllText(m_path, TomlSerializer.Serialize(root));
			Status = string.Empty;
		} catch (Exception e) {
			Status = $"Could not write the project file: {e.Message}";
		}
	}
}
