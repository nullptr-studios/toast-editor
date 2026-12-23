/**
 * @file AssetBrowserSettings.cs
 * @author Xein
 * @date 25 Sep 2026
 * @brief Asset browser view options (per user) and the project's asset tags (shared in `config/editor.toml`)
 * @ingroup editor_assets
 */

// AssetBrowserSettings.cs
// 24 Sep 2026
//

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Media;
using Avalonia.Threading;
using editor.Engine;
using Tomlyn;
using Tomlyn.Model;

namespace editor.Assets;

/**
 * @brief Tile size in the asset grid
 * @ingroup editor_assets
 */
public enum AssetCardSize { Small/**< Small tiles. */, Medium/**< Default. */, Large/**< Large tiles. */ }

/**
 * @brief Grid sort order
 * @ingroup editor_assets
 */
public enum AssetSortBy { Name/**< By name. */, Type/**< By type, then name. */, Modified/**< By meta modified time. */ }

/**
 * @brief Where search looks
 * @ingroup editor_assets
 */
public enum AssetSearchScope { Everywhere/**< Every root. */, CurrentFolder/**< The open folder and below. */ }

/**
 * @brief A project asset tag: a stable id, a name and a color
 *
 * Assets store tag ids in their meta `tags`, so renaming or recoloring a
 * tag doesn't touch any asset. Changing Name or Color schedules a save.
 *
 * @ingroup editor_assets
 * @mainthread
 */
public sealed class AssetTag : INotifyPropertyChanged {
	private Color m_color;
	private int m_assetCount;
	private string m_name;

	/**
	 * @brief Makes a tag
	 * @param id     Stable id (a UID)
	 * @param name   Display name
	 * @param color  Chip color
	 */
	public AssetTag(string id, string name, Color color) {
		Id = id;
		m_name = name;
		m_color = color;
		Brush = new SolidColorBrush(color);
	}

	public string Id { get; }

	public string Name {
		get => m_name;
		set {
			if (m_name == value) return;
			m_name = value;
			Notify();
			AssetBrowserSettings.ScheduleSave();
		}
	}

	public Color Color {
		get => m_color;
		set {
			if (m_color == value) return;
			m_color = value;
			Brush = new SolidColorBrush(value);
			Notify();
			Notify(nameof(Brush));
			AssetBrowserSettings.ScheduleSave();
		}
	}

	public IBrush Brush { get; private set; }

	public int AssetCount {
		get => m_assetCount;
		set {
			if (m_assetCount == value) return;
			m_assetCount = value;
			Notify();
			Notify(nameof(AssetCountText));
		}
	}

	public string AssetCountText => AssetCount == 1 ? "1 asset" : $"{AssetCount} assets";

	public event PropertyChangedEventHandler? PropertyChanged;

	/**
	 * @brief Updates name and color from disk without scheduling a save
	 * @param name   Name
	 * @param color  Color
	 */
	internal void SetSilently(string name, Color color) {
		if (m_name != name) {
			m_name = name;
			Notify(nameof(Name));
		}

		if (m_color != color) {
			m_color = color;
			Brush = new SolidColorBrush(color);
			Notify(nameof(Color));
			Notify(nameof(Brush));
		}
	}

	/**
	 * @brief Raises PropertyChanged
	 * @param name  Property name
	 */
	private void Notify([CallerMemberName] string? name = null) {
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
	}
}

/**
 * @brief Asset browser options and the project tag list
 *
 * Two storage places:
 * - View options are user settings in the engine's `editor` group, keys
 *   `editor.asset_browser.<name>`: show_tags, show_type_badge, card_size,
 *   show_core, show_cache (default off), sort_by, folders_first,
 *   search_scope, confirm_delete, hidden_patterns. They're read only when
 *   the engine is ready.
 * - Tags are project data in `config/editor.toml` under
 *   `[[asset_browser.tags]]` with id, name and `#rrggbb` color, so the
 *   whole team shares them.
 *
 * Every Set* call raises #Changed and schedules a save 400ms later (a
 * DispatcherTimer, so UI thread only).
 *
 * @ingroup editor_assets
 * @mainthread
 * @see editor_settings
 */
public static class AssetBrowserSettings {
	private const string EditorKey = "editor";
	private const string SectionKey = "asset_browser";
	private const string TagsKey = "tags";
	private const string PrefPrefix = EditorKey + "." + SectionKey + ".";

	private static DispatcherTimer? s_saveTimer;
	private static List<Regex> s_hiddenRegexes = [];

	public static ObservableCollection<AssetTag> Tags { get; } = [];

	public static bool ShowTags { get; private set; } = true;
	public static bool ShowTypeBadge { get; private set; } = true;
	public static AssetCardSize CardSize { get; private set; } = AssetCardSize.Medium;
	public static bool ShowCore { get; private set; } = true;
	public static bool ShowCache { get; private set; }
	public static AssetSortBy SortBy { get; private set; } = AssetSortBy.Name;
	public static bool FoldersFirst { get; private set; } = true;
	public static AssetSearchScope SearchScope { get; private set; } = AssetSearchScope.Everywhere;
	public static bool ConfirmDelete { get; private set; } = true;
	public static IReadOnlyList<string> HiddenPatterns { get; private set; } = [];

	public static event Action? Changed;
	public static event Action<bool>? Saved;

	public static void Reset() {
		s_saveTimer?.Stop();
		Tags.Clear();
		ApplyDefaults();
		Changed?.Invoke();
	}

	/**
	 * @brief Reloads options and tags, a pending save is flushed first
	 *
	 * Existing AssetTag objects are updated in place and reordered rather
	 * than replaced, so bindings to them survive. Duplicate or empty ids in
	 * the file are skipped, bad colors become gray, and an unreadable file
	 * leaves the list empty.
	 */
	public static void Load() {
		if (s_saveTimer?.IsEnabled == true) Save();

		ApplyDefaults();
		var loaded = new List<(string Id, string Name, Color Color)>();

		// user setting
		if (ToastEngine.IsEngineReady) LoadPreferences();

		if (TagsFile() is { } path && File.Exists(path))
			try {
				var root = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path));
				if (root is not null && root.TryGetValue(SectionKey, out var s) && s is TomlTable section &&
				    section.TryGetValue(TagsKey, out var t) && t is TomlTableArray tags)
					foreach (var tag in tags) {
						var id = tag.TryGetValue("id", out var i) ? i?.ToString() : null;
						if (string.IsNullOrWhiteSpace(id) || loaded.Any(l => l.Id == id)) continue;
						var name = tag.TryGetValue("name", out var n) ? n?.ToString() ?? "" : "";
						var color = tag.TryGetValue("color", out var c) && Color.TryParse(c?.ToString(), out var parsed)
							? parsed
							: Colors.Gray;
						loaded.Add((id, name, color));
					}
			} catch {
			}

		// Merge into the live collection: drop gone tags, then insert, update
		// and move so the order matches the file.
		for (var i = Tags.Count - 1; i >= 0; i--)
			if (loaded.All(l => l.Id != Tags[i].Id))
				Tags.RemoveAt(i);

		for (var i = 0; i < loaded.Count; i++) {
			var (id, name, color) = loaded[i];
			var existing = Tags.FirstOrDefault(tag => tag.Id == id);
			if (existing is null) {
				Tags.Insert(i, new AssetTag(id, name, color));
				continue;
			}

			existing.SetSilently(name, color);
			var from = Tags.IndexOf(existing);
			if (from != i) Tags.Move(from, i);
		}

		RebuildHiddenRegexes();
		Changed?.Invoke();
	}

	/**
	 * @brief Tag by id
	 * @param id  Tag id
	 * @return Tag, or null
	 */
	public static AssetTag? ById(string id) {
		return Tags.FirstOrDefault(t => t.Id == id);
	}

	/**
	 * @brief Tag by name, ignoring case (used by the `Tag=` search filter)
	 * @param name  Name
	 * @return Tag, or null
	 */
	public static AssetTag? ByName(string name) {
		return Tags.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
	}

	/**
	 * @brief Known tags among some ids, in tag list order
	 * @param ids  Tag ids
	 * @return Tags
	 */
	public static IReadOnlyList<AssetTag> Resolve(IReadOnlyCollection<string> ids) {
		if (ids.Count == 0 || Tags.Count == 0) return [];
		return Tags.Where(t => ids.Contains(t.Id)).ToList();
	}

	/**
	 * @brief Adds a tag with a new UID
	 * @param name   Name
	 * @param color  Color
	 * @return The tag
	 */
	public static AssetTag AddTag(string name, Color color) {
		var tag = new AssetTag(UidGenerator.Generate(), name, color);
		Tags.Add(tag);
		Commit();
		return tag;
	}

	/**
	 * @brief Removes a tag from the list only; metas keep the id (it just stops resolving)
	 * @param tag  Tag
	 */
	public static void RemoveTag(AssetTag tag) {
		if (!Tags.Remove(tag)) return;
		Commit();
	}

	/**
	 * @brief Every meta in the project databases that has the tag (reads every meta)
	 * @param tagId  Tag id
	 * @return Meta paths
	 */
	public static List<string> FindTaggedMetas(string tagId) {
		var result = new List<string>();
		if (!ProjectContext.IsInitialized) return result;
		foreach (var root in ProjectContext.DatabaseRoots) {
			if (!Directory.Exists(root)) continue;
			foreach (var meta in MetaFile.FindAll(root))
				if (MetaFile.ReadHeader(meta)?.Tags?.Contains(tagId) == true)
					result.Add(meta);
		}

		return result;
	}

	/**
	 * @brief Strips the tag from every meta, then removes it from the list
	 * @param tag  Tag
	 */
	public static void DeleteTag(AssetTag tag) {
		foreach (var meta in FindTaggedMetas(tag.Id)) {
			var remaining = MetaFile.ReadHeader(meta)?.Tags?.Where(id => id != tag.Id).ToList() ?? [];
			MetaFile.SetTags(meta, remaining);
		}

		RemoveTag(tag);
	}

	/**
	 * @brief Moves a tag in the list; out-of-range moves are ignored
	 * @param tag    Tag
	 * @param delta  Positions (-1 up, +1 down)
	 */
	public static void MoveTag(AssetTag tag, int delta) {
		var from = Tags.IndexOf(tag);
		var to = from + delta;
		if (from < 0 || to < 0 || to >= Tags.Count) return;
		Tags.Move(from, to);
		Commit();
	}

	/**
	 * @brief Sets #ShowTags
	 * @param value  New value
	 */
	public static void SetShowTags(bool value) => Set(ShowTags, value, v => ShowTags = v);

	/**
	 * @brief Sets #ShowTypeBadge
	 * @param value  New value
	 */
	public static void SetShowTypeBadge(bool value) => Set(ShowTypeBadge, value, v => ShowTypeBadge = v);

	/**
	 * @brief Sets #CardSize
	 * @param value  New value
	 */
	public static void SetCardSize(AssetCardSize value) => Set(CardSize, value, v => CardSize = v);

	/**
	 * @brief Sets #ShowCore
	 * @param value  New value
	 */
	public static void SetShowCore(bool value) => Set(ShowCore, value, v => ShowCore = v);

	/**
	 * @brief Sets #ShowCache
	 * @param value  New value
	 */
	public static void SetShowCache(bool value) => Set(ShowCache, value, v => ShowCache = v);

	/**
	 * @brief Sets #SortBy
	 * @param value  New value
	 */
	public static void SetSortBy(AssetSortBy value) => Set(SortBy, value, v => SortBy = v);

	/**
	 * @brief Sets #FoldersFirst
	 * @param value  New value
	 */
	public static void SetFoldersFirst(bool value) => Set(FoldersFirst, value, v => FoldersFirst = v);

	/**
	 * @brief Sets #SearchScope
	 * @param value  New value
	 */
	public static void SetSearchScope(AssetSearchScope value) => Set(SearchScope, value, v => SearchScope = v);

	/**
	 * @brief Sets #ConfirmDelete
	 * @param value  New value
	 */
	public static void SetConfirmDelete(bool value) => Set(ConfirmDelete, value, v => ConfirmDelete = v);

	/**
	 * @brief Sets #HiddenPatterns (trimmed, empties and duplicates dropped)
	 * @param value  Patterns
	 */
	public static void SetHiddenPatterns(IReadOnlyList<string> value) {
		var clean = value.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct().ToList();
		if (clean.SequenceEqual(HiddenPatterns)) return;
		HiddenPatterns = clean;
		RebuildHiddenRegexes();
		Commit();
	}

	/**
	 * @brief Whether a file or folder name matches a hidden pattern
	 * @param name  Name only, not a path
	 * @return Hidden
	 */
	public static bool IsHidden(string name) {
		foreach (var regex in s_hiddenRegexes)
			if (regex.IsMatch(name))
				return true;
		return false;
	}

	internal static void ScheduleSave() {
		if (s_saveTimer is null) {
			s_saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
			s_saveTimer.Tick += (_, _) => {
				s_saveTimer.Stop();
				Save();
			};
		}

		s_saveTimer.Stop();
		s_saveTimer.Start();
	}

	/**
	 * @brief Writes the tags into `config/editor.toml` (other tables in the file are kept) and the view options into user settings
	 * @return False with no project or on any error, raises #Saved either way
	 */
	public static bool Save() {
		s_saveTimer?.Stop();
		if (TagsFile() is not { } path) {
			Saved?.Invoke(false);
			return false;
		}

		try {
			// only the tags are written here
			var root = (File.Exists(path) ? TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path)) : null) ?? [];
			if (!root.TryGetValue(SectionKey, out var s) || s is not TomlTable section) {
				section = new TomlTable();
				root[SectionKey] = section;
			}

			var tags = new TomlTableArray();
			foreach (var tag in Tags)
				tags.Add(new TomlTable {
					["id"] = tag.Id,
					["name"] = tag.Name,
					["color"] = $"#{tag.Color.R:x2}{tag.Color.G:x2}{tag.Color.B:x2}"
				});

			if (tags.Count > 0) section[TagsKey] = tags;
			else section.Remove(TagsKey);
			if (section.Count == 0) root.Remove(SectionKey);

			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllText(path, TomlSerializer.Serialize(root));

			var ok = !ToastEngine.IsEngineReady || SavePreferences();
			Saved?.Invoke(ok);
			return ok;
		} catch {
			Saved?.Invoke(false);
			return false;
		}
	}

	private static void LoadPreferences() {
		static bool Flag(string id, bool fallback) => ToastSettings.Flag(PrefPrefix + id, fallback);

		static T Choice<T>(string id, T fallback) where T : struct, Enum =>
			Enum.TryParse<T>(ToastSettings.GetText(PrefPrefix + id), true, out var parsed) ? parsed : fallback;

		ShowTags = Flag("show_tags", true);
		ShowTypeBadge = Flag("show_type_badge", true);
		CardSize = Choice("card_size", AssetCardSize.Medium);
		ShowCore = Flag("show_core", true);
		ShowCache = Flag("show_cache", false);
		SortBy = Choice("sort_by", AssetSortBy.Name);
		FoldersFirst = Flag("folders_first", true);
		SearchScope = Choice("search_scope", AssetSearchScope.Everywhere);
		ConfirmDelete = Flag("confirm_delete", true);
		HiddenPatterns = ParsePatterns(ToastSettings.GetText(PrefPrefix + "hidden_patterns"));
	}

	/**
	 * @brief Writes the view options and saves the `editor` settings group
	 * @return Save result
	 */
	private static bool SavePreferences() {
		ToastSettings.SetBool(PrefPrefix + "show_tags", ShowTags);
		ToastSettings.SetBool(PrefPrefix + "show_type_badge", ShowTypeBadge);
		ToastSettings.SetText(PrefPrefix + "card_size", CardSize.ToString(), out _);
		ToastSettings.SetBool(PrefPrefix + "show_core", ShowCore);
		ToastSettings.SetBool(PrefPrefix + "show_cache", ShowCache);
		ToastSettings.SetText(PrefPrefix + "sort_by", SortBy.ToString(), out _);
		ToastSettings.SetBool(PrefPrefix + "folders_first", FoldersFirst);
		ToastSettings.SetText(PrefPrefix + "search_scope", SearchScope.ToString(), out _);
		ToastSettings.SetBool(PrefPrefix + "confirm_delete", ConfirmDelete);
		ToastSettings.SetText(PrefPrefix + "hidden_patterns", FormatPatterns(HiddenPatterns), out _);
		return ToastSettings.SaveGroup(EditorKey);
	}

	/**
	 * @brief Joins patterns as `"a";"b"` with `\` escapes
	 * @param patterns  Patterns
	 * @return Setting text
	 */
	private static string FormatPatterns(IEnumerable<string> patterns) =>
		string.Join(';', patterns.Select(p => $"\"{p.Replace("\\", "\\\\").Replace("\"", "\\\"")}\""));

	/**
	 * @brief Reverse of FormatPatterns(); also takes unquoted `a;b`
	 * @param text  Setting text
	 * @return Patterns
	 */
	private static List<string> ParsePatterns(string text) {
		var result = new List<string>();
		var current = new System.Text.StringBuilder();
		var quoted = false;
		for (var i = 0; i <= text.Length; i++) {
			if (i == text.Length || (text[i] == ';' && !quoted)) {
				var item = current.ToString().Trim();
				if (item.Length > 0) result.Add(item);
				current.Clear();
				continue;
			}

			var c = text[i];
			if (c == '\\' && quoted && i + 1 < text.Length) current.Append(text[++i]);
			else if (c == '"') quoted = !quoted;
			else current.Append(c);
		}

		return result;
	}

	/**
	 * @brief Assigns and commits when the value differs
	 * @tparam T       Option type
	 * @param current  Current value
	 * @param value    New value
	 * @param assign   Setter
	 */
	private static void Set<T>(T current, T value, Action<T> assign) {
		if (EqualityComparer<T>.Default.Equals(current, value)) return;
		assign(value);
		Commit();
	}

	private static void Commit() {
		Changed?.Invoke();
		ScheduleSave();
	}

	private static void ApplyDefaults() {
		ShowTags = true;
		ShowTypeBadge = true;
		CardSize = AssetCardSize.Medium;
		ShowCore = true;
		ShowCache = false;
		SortBy = AssetSortBy.Name;
		FoldersFirst = true;
		SearchScope = AssetSearchScope.Everywhere;
		ConfirmDelete = true;
		HiddenPatterns = [];
		s_hiddenRegexes = [];
	}

	private static void RebuildHiddenRegexes() {
		s_hiddenRegexes = HiddenPatterns
			.Select(p => new Regex(
				"^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
				RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
			.ToList();
	}

	/**
	 * @brief `<project>/config/editor.toml`
	 * @return Path, or null with no project
	 */
	public static string? TagsFile() {
		if (!ProjectContext.IsInitialized) return null;
		return Path.Combine(ProjectContext.ProjectPath, "config", EditorKey + ".toml");
	}
}
