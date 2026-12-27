/**
 * @file ProjectContext.cs
 * @author Xein
 * @date 06 Jun 2026
 * @brief The open project: its folders, virtual path schemes, and project-level setup and reload
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using editor.Engine;
using editor.Extensions;
using editor.Workspace;
using Proto.Events;
using Tomlyn;
using Tomlyn.Model;

namespace editor.Assets;

/**
 * @brief Static state for the open project and the virtual path schemes
 *
 * Folder layout under the project root:
 * - `artwork/` raw sources (`artwork://`)
 * - `assets/` and any other databases listed in `config/project.toml`
 *   (`assets://`, `<db>://`)
 * - `.toast/` editor cache (`cache://`), with the engine's own cache in
 *   `.toast/cache` and save data in `.toast/save_data` (`saved://`)
 * - `config/` (`config://`), and the root itself (`project://`)
 *
 * `core://` is the SDK's assets folder; each loaded extension with an
 * `assets/` folder is mounted at `core://<extension name>/`.
 *
 * Resolve() and ToVirtual() convert between the two forms; both pick the
 * most specific match. Initialize() runs from the ToastEngine constructor
 * before the engine starts; Reset() when the project closes.
 *
 * @ingroup editor_assets
 * @mainthread
 * @see editor_assets
 */
public static class ProjectContext {
	private static readonly Dictionary<string, string> s_schemes = new();

	public static string ProjectPath { get; private set; } = "";
	public static string ArtworkPath { get; private set; } = "";
	public static string AssetsPath { get; private set; } = "";
	public static string CachePath { get; private set; } = "";
	public static string EngineCachePath => string.IsNullOrEmpty(CachePath) ? "" : Path.Combine(CachePath, "cache");
	public static string CorePath { get; private set; } = "";
	public static string SavedPath { get; private set; } = "";
	public static bool IsInitialized { get; private set; }

	public static IReadOnlyList<string> Databases { get; private set; } = ["assets"];

	public static IReadOnlyList<string> Languages { get; private set; } = ["en"];

	public static IEnumerable<string> DatabaseRoots => Databases.Select(db => Path.Combine(ProjectPath, db));

	private static IReadOnlyList<(string Name, string Folder)> s_coreMounts = [];

	public static IReadOnlyList<(string Name, string Folder)> CoreMounts => s_coreMounts;

	public static IEnumerable<string> CoreRoots => new[] { CorePath }.Concat(s_coreMounts.Select(m => m.Folder));

	public static IEnumerable<string> AllRoots => DatabaseRoots.Concat(CoreRoots);

	/**
	 * @brief Re-reads which extensions are loaded and remounts their `assets/` folders
	 *
	 * When the set changed: re-registers schemes, rebuilds the asset
	 * database, restarts the stub watchers and raises #AssetsChanged.
	 *
	 * @return True when the mounts changed
	 */
	public static bool RefreshCoreMounts() {
		if (!IsInitialized) return false;

		var mounts = ExtensionList.Read()
			.Where(e => e.Loaded && e.Enabled && e.Name.Length > 0 && e.Install.Length > 0)
			.Select(e => (e.Name, Folder: Path.GetFullPath(Path.Combine(e.Install, "assets"))))
			.Where(m => Directory.Exists(m.Folder))
			.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
			.ToList();
		if (mounts.SequenceEqual(s_coreMounts)) return false;

		s_coreMounts = mounts;
		RegisterSchemes();
		AssetDatabase.RebuildAssetDatabase();
		UIBindStubGenerator.StartWatching();
		DataSchemaStubGenerator.StartWatching();
		RaiseAssetsChanged();
		return true;
	}

	public static event Action? AssetsChanged;

	public static event Action? LanguagesChanged;

	public static void RefreshLanguages() {
		if (!IsInitialized) return;

		var languages = ReadLanguagesFromProject(ProjectPath);
		if (languages.SequenceEqual(Languages)) return;
		Languages = languages;
		LanguagesChanged?.Invoke();
	}

	public static void RaiseAssetsChanged() {
		AssetsChanged?.Invoke();
		Events.Send(new ReloadAssetsManifest());
	}

	public static void Reset() {
		UIBindStubGenerator.StopWatching();
		DataSchemaStubGenerator.StopWatching();
		SchemaEditorState.Reset();
		AssetDatabase.Reset();
		AssetStore.Close();
		IsInitialized = false;
		ProjectPath = ArtworkPath = AssetsPath = CachePath = CorePath = SavedPath = "";
		Databases = ["assets"];
		Languages = ["en"];
		s_coreMounts = [];
		s_schemes.Clear();
		AssetBrowserSettings.Reset();
	}

	/**
	 * @brief Opens a project: sets paths, reads databases and languages, registers schemes, creates folders, opens the store and starts the stub generators
	 * @param projectPath  Project root
	 * @param corePath     SDK assets folder
	 */
	public static void Initialize(string projectPath, string corePath) {
		ProjectPath = Path.GetFullPath(projectPath);
		ArtworkPath = Path.Combine(ProjectPath, "artwork");
		AssetsPath = Path.Combine(ProjectPath, "assets");
		CachePath = Path.Combine(ProjectPath, ".toast");
		SavedPath = Path.Combine(ProjectPath, ".toast", "save_data");
		CorePath = Path.GetFullPath(corePath);

		Databases = ReadDatabasesFromProject(ProjectPath);
		Languages = ReadLanguagesFromProject(ProjectPath);

		RegisterSchemes();
		EnsureDirectories();
		IsInitialized = true;
		AssetStore.Open();
		AssetBrowserSettings.Load();
		UIBindStubGenerator.Generate();
		UIBindStubGenerator.StartWatching();
		DataSchemaStubGenerator.Generate();
		DataSchemaStubGenerator.StartWatching();
	}

	/**
	 * @brief Asks the engine to write `.toast/lua/asset_types.d.lua` from its registered asset types (runtime names, so stubs match), needs a running engine
	 * @param log  Optional log sink
	 */
	public static void GenerateAssetTypeStubs(Action<string>? log = null) {
		var path = Path.Combine(CachePath, "lua", "asset_types.d.lua");
		if (!ToastEngine.IsEngineReady) {
			log?.Invoke("Engine not ready, asset_types.d.lua not regenerated yet");
			return;
		}
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		if (!ToastEngine.GenerateAssetTypeStubs(path)) log?.Invoke($"warning: failed to write {path}");
	}

	/**
	 * @brief Fills `.toast/lua` with every Lua definition file the language server needs
	 *
	 * Copies `core/lua/*.lua`, the game library's `lib/lua/*.lua` (and the stubs
	 * its build generates in `lib/out/lua`), and from each built extension in `.toast/cache/extensions`
	 * both its hand-written `out/assets/lua/*.lua` and the stubs its build
	 * generates in `out/lua` (`<namespace>.types.d.lua`, `<namespace>.events.d.lua`).
	 * Then it regenerates the UI, data and asset type
	 * stubs, and writes a `.luarc.json` pointing at `.toast/lua` if the
	 * project has none.
	 *
	 * @param log  Optional log sink
	 * @see scripting_overview
	 */
	public static void SyncLuaDefinitions(Action<string>? log = null) {
		// Copy shipped definitions from core and from built extensions.
		var src = Path.Combine(CorePath, "lua");
		var dst = Path.Combine(CachePath, "lua");
		Directory.CreateDirectory(dst);

		// the game's own C++ library: hand-written stubs in lib/lua, generated ones in lib/out/lua
		var sources = new List<string> { src, Path.Combine(ProjectPath, "lib", "lua"), Path.Combine(ProjectPath, "lib", "out", "lua") };
		var extensions = Path.Combine(EngineCachePath, "extensions");
		if (Directory.Exists(extensions))
			foreach (var extension in Directory.EnumerateDirectories(extensions)) {
				sources.Add(Path.Combine(extension, "out", "assets", "lua"));
				// reflection stubs for the extension's nodes, structs and events, written by the toast.extension rule
				sources.Add(Path.Combine(extension, "out", "lua"));
			}

		var count = 0;
		foreach (var folder in sources.Where(Directory.Exists))
		foreach (var file in Directory.EnumerateFiles(folder, "*.lua")) {
			File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), true);
			count++;
		}

		if (count > 0) log?.Invoke($"Copied {count} lua definition file(s) -> {dst}");
		else log?.Invoke($"warning: no lua definitions found in {src} or the extensions");

		// Generated stubs.
		UIBindStubGenerator.Generate();
		DataSchemaStubGenerator.Generate();

		// Asset markers are unavailable until the engine starts.
		GenerateAssetTypeStubs(log);

		// A default LuaLS config, only if the project has none.
		var luarc = Path.Combine(ProjectPath, ".luarc.json");
		if (File.Exists(luarc)) return;
		File.WriteAllText(luarc,
			"""
			{
				"$schema": "https://raw.githubusercontent.com/LuaLS/lua-language-server/master/setting/schema.json",
				"runtime.version": "Lua 5.4",
				"workspace.library": [".toast/lua"],
				"workspace.checkThirdParty": false
			}
			""" + Environment.NewLine);
		log?.Invoke("Wrote .luarc.json");
	}

	public static void ReloadProjectSettings() {
		if (!IsInitialized) return;

		Databases = ReadDatabasesFromProject(ProjectPath);
		Languages = ReadLanguagesFromProject(ProjectPath);
		RegisterSchemes();
		EnsureDirectories();
		AssetBrowserSettings.Load();
		LanguagesChanged?.Invoke();

		ToastEngine.ReloadProjectSettings();
		AssetDatabase.RebuildAssetDatabase();
		RaiseAssetsChanged();
	}

	public static string Resolve(string virtualPath) {
		// longest scheme wins since the extension mount is nested in the core scheme
		string? bestScheme = null;
		var bestRoot = "";
		foreach (var (scheme, root) in s_schemes)
			if (virtualPath.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) && (bestScheme is null || scheme.Length > bestScheme.Length)) {
				bestScheme = scheme;
				bestRoot = root;
			}

		if (bestScheme is not null) {
			var relative = virtualPath[bestScheme.Length..].Replace('/', Path.DirectorySeparatorChar);
			return Path.GetFullPath(Path.Combine(bestRoot, relative));
		}

		return Path.GetFullPath(virtualPath);
	}

	// longest root wins so the assets scheme beats project
	public static string? ToVirtual(string realPath) {
		var canonical = Path.GetFullPath(realPath);
		string? bestScheme = null;
		string? bestRelative = null;
		var bestLen = -1;

		foreach (var (scheme, root) in s_schemes) {
			var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
			if (canonical.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) && rootFull.Length > bestLen) {
				bestLen = rootFull.Length;
				bestScheme = scheme;
				bestRelative = canonical[rootFull.Length..].Replace(Path.DirectorySeparatorChar, '/');
			}
		}

		return bestScheme is not null ? bestScheme + bestRelative : null;
	}

	public static bool IsUnderContentDatabase(string realPath) {
		var canonical = Path.GetFullPath(realPath);
		foreach (var root in DatabaseRoots) {
			var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
			if (canonical.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
				return true;
		}

		return false;
	}

	public static bool IsDatabaseRoot(string realPath) {
		var canonical = Path.GetFullPath(realPath);
		foreach (var root in DatabaseRoots)
			if (string.Equals(canonical, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
				return true;
		return false;
	}

	public static bool IsUnderCore(string realPath) {
		if (!IsInitialized) return false;
		var canonical = Path.GetFullPath(realPath);
		foreach (var core in CoreRoots) {
			var root = Path.GetFullPath(core);
			if (string.Equals(canonical, root, StringComparison.OrdinalIgnoreCase) ||
			    canonical.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
				return true;
		}

		return false;
	}

	private static void RegisterSchemes() {
		s_schemes.Clear();

		s_schemes["project://"] = ProjectPath;
		s_schemes["artwork://"] = ArtworkPath;
		s_schemes["cache://"] = CachePath;
		s_schemes["core://"] = CorePath;
		s_schemes["saved://"] = SavedPath;
		s_schemes["config://"] = Path.Combine(ProjectPath, "config");
		foreach (var (name, folder) in s_coreMounts)
			s_schemes[$"core://{name}/"] = folder;

		foreach (var db in Databases)
			s_schemes[db + "://"] = Path.Combine(ProjectPath, db);
	}

	// The members between SyncLuaDefinitions() and here are documented in
	// detached blocks below. The raw string literal in SyncLuaDefinitions()
	// throws off comment parsing for the next few members, so comments
	// placed directly on them aren't reliable.

	/**
	 * @fn editor::Assets::ProjectContext::ReloadProjectSettings()
	 * @brief Re-reads project settings after they're saved: databases, languages, schemes, browser settings, the engine's copy, and the asset database
	 */

	/**
	 * @fn editor::Assets::ProjectContext::Resolve(string virtualPath)
	 * @brief Virtual path to real path; the longest matching scheme wins, since extension mounts are nested in `core://`
	 *
	 * @code
	 * ProjectContext.Resolve("assets://ui/hud.rml");      // <project>/assets/ui/hud.rml
	 * ProjectContext.Resolve("core://toast-input/x.lua"); // <extension install>/assets/x.lua
	 * @endcode
	 *
	 * @param virtualPath  Virtual path (scheme match ignores case), a path with no known scheme is treated as a real path
	 * @return Absolute real path
	 */

	/**
	 * @fn editor::Assets::ProjectContext::ToVirtual(string realPath)
	 * @brief Real path to virtual path; the longest matching root wins, so a file in `assets/` is `assets://`, not `project://assets/`
	 * @param realPath  Any path
	 * @return Virtual path with forward slashes, or null when outside every root; a root itself (no trailing separator) also gives null
	 */

	/**
	 * @fn editor::Assets::ProjectContext::IsUnderContentDatabase(string realPath)
	 * @brief Whether a path is inside (not equal to) a database root
	 * @param realPath  Path
	 * @return Containment
	 */

	/**
	 * @fn editor::Assets::ProjectContext::IsDatabaseRoot(string realPath)
	 * @brief Whether a path is a database root folder
	 * @param realPath  Path
	 * @return True for a root
	 */

	/**
	 * @fn editor::Assets::ProjectContext::IsUnderCore(string realPath)
	 * @brief Whether a path is a core root or inside one (read-only in the browser)
	 * @param realPath  Path
	 * @return True for core content
	 */

	/**
	 * @fn editor::Assets::ProjectContext::RegisterSchemes()
	 * @brief Rebuilds the scheme table from the current paths, mounts and databases
	 */

	/**
	 * @var editor::Assets::ProjectContext::NewLine
	 * @brief Not a real member: doxygen's misreading of the raw string literal in SyncLuaDefinitions()
	 */

	/**
	 * @fn editor::Assets::ProjectContext::Invoke("Wrote .luarc.json")
	 * @brief Not a real member: doxygen's misreading of the raw string literal in SyncLuaDefinitions()
	 * @return Nothing; there's no such function
	 */

	/**
	 * @brief Reads a settings group: `config/<group>.toml`, else the first `*.toast` file (older layout)
	 * @param projectPath  Project root
	 * @param group        Group name
	 * @param legacyKey    Table inside the `.toast` file, or null for its root table
	 * @return The table, or null when missing or unreadable
	 */
	private static TomlTable? ReadProjectTable(string projectPath, string group, string? legacyKey = null) {
		try {
			var groupFile = Path.Combine(projectPath, "config", group + ".toml");
			if (File.Exists(groupFile))
				return TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(groupFile));

			var toastFile = Directory.EnumerateFiles(projectPath, "*.toast").FirstOrDefault();
			if (toastFile is null) return null;

			var table = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(toastFile));
			if (legacyKey is null) return table;
			return table?[legacyKey] as TomlTable;
		} catch {
			// ignored
		}

		return null;
	}

	public static string ReadProjectId() {
		try {
			var file = Directory.EnumerateFiles(ProjectPath, "*.toast").FirstOrDefault();
			var table = file is null ? null : TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(file));
			foreach (var key in new[] { "id", "name" })
				if (table is not null && table.TryGetValue(key, out var value) && value is string { Length: > 0 } text) return text;
		} catch (Exception e) {
			Log.Warn($"Could not read the project's id: {e.Message}");
		}
		return "";
	}

	/**
	 * @brief `project.databases`, or `["assets"]`
	 * @param projectPath  Project root
	 * @return Database names
	 */
	private static IReadOnlyList<string> ReadDatabasesFromProject(string projectPath) {
		// TomlTable's indexer throws on a missing key, so look it up with TryGetValue:
		// a manifest without `databases` is normal and means the default.
		if (ReadProjectTable(projectPath, "project") is { } table && table.TryGetValue("databases", out var value)
			&& value is TomlArray dbs) {
			var list = dbs.Select(d => d?.ToString() ?? "").Where(s => s.Length > 0).ToList();
			return list.Count > 0 ? list : ["assets"];
		}

		return ["assets"];
	}

	/**
	 * @brief `ui.languages`, or `["en"]`
	 * @param projectPath  Project root
	 * @return Language codes
	 */
	private static IReadOnlyList<string> ReadLanguagesFromProject(string projectPath) {
		if (ReadProjectTable(projectPath, "ui", "ui") is { } table && table.TryGetValue("languages", out var value)
			&& value is TomlArray langs) {
			var list = langs.Select(l => l?.ToString() ?? "").Where(s => s.Length > 0).ToList();
			return list.Count > 0 ? list : ["en"];
		}

		return ["en"];
	}

	private static void EnsureDirectories() {
		Directory.CreateDirectory(AssetsPath);
		Directory.CreateDirectory(ArtworkPath);
		Directory.CreateDirectory(CachePath);
		Directory.CreateDirectory(Path.Combine(CachePath, "thumbnails"));
		Directory.CreateDirectory(Path.Combine(CachePath, "autosaves"));
		Directory.CreateDirectory(Path.Combine(CachePath, "layouts"));

		foreach (var root in DatabaseRoots)
			Directory.CreateDirectory(root);
	}
}
