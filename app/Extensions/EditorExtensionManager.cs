/**
 * @file EditorExtensionManager.cs
 * @author Xein
 * @date 13 Dec 2026
 * @brief Builds, loads, hot-reloads and unloads the C# editor extensions of loaded extensions; also the extension list and commands
 * @ingroup editor_extensions
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using editor.Assets;
using editor.Assets.Types;
using editor.Engine;

namespace editor.Extensions;

/**
 * @brief Where an extension's editor extension is in its build and load cycle
 * @ingroup editor_extensions
 */
public enum ExtensionState {
	Building,
	Loaded,
	Failed
}

/**
 * @brief Build and load status of one extension's editor extension, shown on its card in Project settings > Extensions
 * @ingroup editor_extensions
 */
public sealed class ExtensionStatus {
	public required string ExtensionId { get; init; }
	public ExtensionState State { get; set; }
	public string Message { get; set; } = string.Empty;
	public int Generation { get; set; }
	public int ToolCount { get; set; }
}

/**
 * @brief Owns every loaded C# editor extension
 *
 * An extension has an editor extension when its source folder has an
 * `editor/` folder with a `.csproj`. Refresh() compares the loaded
 * extensions with the loaded extensions, unloads the ones that went away, and
 * builds and loads the new ones on the thread pool. Builds run one at a
 * time (#m_buildGate).
 *
 * A build goes to `<project>/.toast/cache/editor_extensions/<id>/<n>/` with the
 * assembly name `<csproj name>.g<n>`, where n goes up with every build, so
 * a new build never fights the still-loaded old DLL for the file. The
 * build passes `-p:ToastEditorLoad=true` (which turns off the IDE preview
 * bits in EditorExtension.props), `-p:ToastEditorDir=<app>/sdk/editor/` and
 * one `-p:ToastExt_<id>=<source folder>/` per extension so an extension can
 * reference another extension's sources.
 *
 * Each extension gets a collectible AssemblyLoadContext. Assemblies the editor
 * already has (Avalonia, CommunityToolkit, the editor itself) always come
 * from the editor, so types match; anything else resolves next to the
 * extension DLL. A FileSystemWatcher on `editor/` rebuilds the extension 600 ms
 * after the last change to a `.cs`, `.axaml` or `.csproj` file.
 *
 * @ingroup editor_extensions
 * @see IEditorExtension, @ref tutorial_editor_tool
 */
public sealed class EditorExtensionManager {
	public static EditorExtensionManager Instance { get; } = new();

	private readonly object m_lock = new();
	private readonly Dictionary<string, LoadedExtension> m_extensions = [];
	private readonly Dictionary<string, ExtensionStatus> m_status = [];
	private readonly Dictionary<string, string> m_savedState = [];
	private readonly Dictionary<string, FileSystemWatcher> m_watchers = [];
	private readonly Dictionary<string, Timer> m_debounce = [];
	private readonly Dictionary<string, FileSystemWatcher> m_nativeWatchers = [];
	private readonly Dictionary<string, Timer> m_nativeDebounce = [];
	private long m_nativeQuietUntil;
	private bool m_nativeBusy;
	private readonly HashSet<string> m_nativePending = [];
	private readonly SemaphoreSlim m_buildGate = new(1, 1);
	private int m_generation;

	public event Action<ViewportTool>? ViewportToolAdded;
	public event Action<ViewportTool>? ViewportToolRemoved;
	public event Action<ToastTool>? ToastToolAdded;

	public event Action<ToastTool>? ToastToolRemoving;
	public event Action? StatusChanged;

	public event Action? ExtensionPointsChanged;

	public event Action? FieldAccessoriesChanged;

	public IReadOnlyList<FieldAccessory> FieldAccessories {
		get {
			lock (m_lock) return m_extensions.Values.SelectMany(p => p.FieldAccessories).OrderBy(t => t.Order).ThenBy(t => t.Id).ToList();
		}
	}

	/**
	 * @brief Asks every extension whether an Inspector field can't be edited right now
	 * @param field  Field or array element
	 * @return True if any of them says so
	 */
	internal bool IsFieldLocked(editor.Workspace.FieldVM field) {
		List<Func<IInspectorField, bool>> locks;
		lock (m_lock) locks = m_extensions.Values.SelectMany(p => p.FieldLocks).ToList();
		if (locks.Count == 0) return false;
		using var view = new editor.Workspace.InspectorFieldRef(field);
		foreach (var locked in locks) {
			try {
				if (locked(view)) return true;
			} catch (Exception ex) {
				Log.Warn($"Field lock failed on {field.ParameterName}: {ex.Message}");
			}
		}
		return false;
	}

	private void RaiseFieldAccessoriesChanged() {
		if (Dispatcher.UIThread.CheckAccess()) FieldAccessoriesChanged?.Invoke();
		else Dispatcher.UIThread.Post(() => FieldAccessoriesChanged?.Invoke());
	}

	public IReadOnlyList<ViewportTool> ViewportTools {
		get {
			lock (m_lock) return m_extensions.Values.SelectMany(p => p.ViewportTools).OrderBy(t => t.Order).ThenBy(t => t.Name).ToList();
		}
	}

	public IReadOnlyList<ToastTool> ToastTools {
		get {
			lock (m_lock) return m_extensions.Values.SelectMany(p => p.ToastTools).ToList();
		}
	}

	public IReadOnlyList<ToolbarItem> ToolbarItems {
		get {
			lock (m_lock) return m_extensions.Values.SelectMany(p => p.ToolbarItems).OrderBy(t => t.Order).ThenBy(t => t.Id).ToList();
		}
	}

	/**
	 * @brief True when an extension lets @p slotType slots take @p assetType, case-insensitive
	 * @param slotType   Slot's asset type
	 * @param assetType  Dragged asset's type
	 * @return Compatibility
	 */
	public bool Accepts(string slotType, string assetType) {
		lock (m_lock) return m_extensions.Values.SelectMany(p => p.Compatibility).Any(c => string.Equals(c.Slot, slotType, StringComparison.OrdinalIgnoreCase) && string.Equals(c.Accepted, assetType, StringComparison.OrdinalIgnoreCase));
	}

	/**
	 * @brief Extra types extensions let @p slotType accept
	 * @param slotType  Slot's asset type
	 * @return Accepted types
	 */
	public IReadOnlyList<string> AcceptedBy(string slotType) {
		lock (m_lock) return m_extensions.Values.SelectMany(p => p.Compatibility).Where(c => string.Equals(c.Slot, slotType, StringComparison.OrdinalIgnoreCase)).Select(c => c.Accepted).ToList();
	}

	/**
	 * @brief Panels extensions added to a settings page
	 * @param pageKey  Page key
	 * @return Panels
	 */
	public IReadOnlyList<SettingsPanel> SettingsPanelsFor(string pageKey) {
		lock (m_lock) return m_extensions.Values.SelectMany(p => p.SettingsPanels).Where(s => s.PageKey == pageKey).ToList();
	}

	public IReadOnlyList<(string Name, Func<GameBuild, Task> Run)> BuildSteps {
		get {
			lock (m_lock) return m_extensions.Values.SelectMany(p => p.BuildSteps).ToList();
		}
	}

	/**
	 * @brief First opener registered for an editor tool name
	 * @param editorTool  BaseAsset.EditorTool value
	 * @return Opener, or null
	 */
	public Action<ToastAsset>? OpenerFor(string editorTool) {
		lock (m_lock) return m_extensions.Values.SelectMany(p => p.Openers).FirstOrDefault(o => o.Key == editorTool).Value;
	}

	/**
	 * @brief First dynamic schema that handles @p assetType
	 * @param assetType  Asset type
	 * @return Provider, or null
	 */
	public IDynamicSchema? DynamicSchemaFor(string assetType) {
		lock (m_lock) return m_extensions.Values.SelectMany(p => p.DynamicSchemas).FirstOrDefault(d => d.AssetTypes.Contains(assetType));
	}

	/**
	 * @brief First extension handler for an editor action id
	 * @param id  Action id
	 * @return Handler, or null
	 */
	public Func<editor.Workspace.HierarchyElement, Task>? ActionFor(string id) {
		lock (m_lock) return m_extensions.Values.SelectMany(p => p.Actions).FirstOrDefault(a => a.Key == id).Value;
	}

	/**
	 * @brief Status of an extension's extension
	 * @param extensionId  Extension id
	 * @return Status, or null when it has no extension or was unloaded
	 */
	public ExtensionStatus? StatusOf(string extensionId) {
		lock (m_lock) return m_status.GetValueOrDefault(extensionId);
	}

	/**
	 * @brief First dockable tool that lists @p assetType
	 * @param assetType  Asset type
	 * @return Tool, or null
	 */
	public ToastTool? ToastToolFor(string assetType) {
		return ToastTools.FirstOrDefault(t => t.AssetTypes.Contains(assetType));
	}

	/**
	 * @brief Brings loaded extensions in line with the loaded extensions
	 *
	 * Called after engine startup, after every extension reload and from the
	 * Extensions page of Project settings. Returns at once; builds run in the background and
	 * report through #StatusChanged.
	 */
	public void Refresh() {
		var infos = ExtensionList.Read();
		var wanted = infos.Where(e => e.Loaded && EditorProjectOf(e) is not null).ToList();

		// Unload extensions whose extension was disabled or removed, then start a
		// build for every wanted extension that isn't loaded and isn't already
		// building. A loaded extension is never rebuilt here; the watcher and
		// ReloadAsync() do that.
		foreach (var id in LoadedIds().Except(wanted.Select(w => w.Id)).ToList()) Unload(id);

		// native hot reload: every loaded extension built from a local folder gets a source watcher
		var native = infos.Where(e => e.Loaded && !e.EditorOnly && IsLocalSource(e)).ToList();
		lock (m_lock) {
			foreach (var id in m_nativeWatchers.Keys.Except(native.Select(n => n.Id)).ToList()) {
				m_nativeWatchers[id].Dispose();
				m_nativeWatchers.Remove(id);
			}
		}
		foreach (var info in native) WatchNative(info);

		foreach (var info in wanted) {
			lock (m_lock) {
				if (m_extensions.ContainsKey(info.Id) || (m_status.TryGetValue(info.Id, out var s) && s.State == ExtensionState.Building)) continue;
			}

			Watch(info);
			_ = Task.Run(() => BuildAndLoad(info));
		}
	}

	/**
	 * @brief Rebuilds and reloads one extension
	 * @param extensionId  Extension id
	 * @return Task of the build and swap; completed at once if the extension has no extension
	 */
	public Task ReloadAsync(string extensionId) {
		var info = ExtensionList.Read().FirstOrDefault(e => e.Id == extensionId);
		if (info is null || EditorProjectOf(info) is null) return Task.CompletedTask;
		return Task.Run(() => BuildAndLoad(info));
	}

	/**
	 * @brief Rebuilds the extensions of @p extensionIds that are loaded right now
	 *
	 * Refresh() never rebuilds a loaded extension, so a native rebuild (F7, an
	 * update) calls this for the extensions it compiled. Extensions that aren't
	 * loaded yet are skipped: Refresh() is already building those.
	 *
	 * @param extensionIds  Extensions that were just rebuilt
	 * @return Task that completes when every rebuild and swap is done
	 */
	public Task RebuildLoadedAsync(IEnumerable<string> extensionIds) {
		var loaded = LoadedIds();
		return Task.WhenAll(extensionIds.Where(loaded.Contains).Select(ReloadAsync));
	}

	/**
	 * @brief Snapshot of the loaded extension ids
	 * @return Ids
	 */
	private List<string> LoadedIds() {
		lock (m_lock) return m_extensions.Keys.ToList();
	}

	/**
	 * @brief First `.csproj` in the extension's `editor/` folder
	 * @param info  Extension
	 * @return Project path, or null when there's no extension
	 */
	private static string? EditorProjectOf(ExtensionInfo info) {
		if (string.IsNullOrEmpty(info.Source)) return null;
		var folder = Path.Combine(info.Source, "editor");
		return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.csproj").FirstOrDefault() : null;
	}

	/**
	 * @brief Updates an extension's status and posts #StatusChanged
	 * @param id       Extension id
	 * @param state    New state
	 * @param message  Message for the extension's card in Project settings > Extensions
	 * @param tools    Tool count
	 */
	private void SetStatus(string id, ExtensionState state, string message, int tools = 0) {
		lock (m_lock) {
			if (!m_status.TryGetValue(id, out var status)) m_status[id] = status = new ExtensionStatus { ExtensionId = id };
			status.State = state;
			status.Message = message;
			status.ToolCount = tools;
			status.Generation = m_generation;
		}

		Dispatcher.UIThread.Post(() => StatusChanged?.Invoke());
	}

	/**
	 * @brief Builds the extension with `dotnet build` and swaps it in on the UI thread
	 *
	 * Runs on a pool thread and blocks it for the whole build. Needs `dotnet`
	 * (the .NET 8 SDK) on the PATH; without it the build fails and the status
	 * says so. A failed build leaves the previous version loaded.
	 *
	 * @param info  Extension to build
	 */
	private void BuildAndLoad(ExtensionInfo info) {
		m_buildGate.Wait();
		try {
			var csproj = EditorProjectOf(info);
			if (csproj is null) return;
			var generation = Interlocked.Increment(ref m_generation);
			SetStatus(info.Id, ExtensionState.Building, "Building the editor tools");

			// Every build gets a fresh output folder and assembly name, because
			// the previous DLL may still be loaded (and locked on Windows) until
			// its load context is collected. Without a project the cache falls
			// back to the temp folder.
			var extensionCache = Path.Combine(ProjectContext.IsInitialized ? ProjectContext.ProjectPath : Path.GetTempPath(), ".toast", "cache", "editor_extensions", info.Id);
			var outDir = Path.Combine(extensionCache, generation.ToString());
			// its own obj so an ide building the same project never restores over it
			var objDir = Path.Combine(extensionCache, "obj") + Path.DirectorySeparatorChar;
			var baseName = Path.GetFileNameWithoutExtension(csproj);
			var assemblyName = $"{baseName}.g{generation}";

			var start = new ProcessStartInfo("dotnet") {
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true
			};
			foreach (var arg in new[] {
				"build", csproj, "-c", "Release", "-o", outDir, $"-p:AssemblyName={assemblyName}",
				"-p:ToastEditorLoad=true", $"-p:BaseIntermediateOutputPath={objDir}",
				$"-p:ToastEditorDir={Path.Combine(AppContext.BaseDirectory, "sdk", "editor")}{Path.DirectorySeparatorChar}", "-nologo", "-v:q", "-clp:ErrorsOnly"
			})
				start.ArgumentList.Add(arg);

			// dots and dashes in the id become underscores
			foreach (var other in ExtensionList.Read().Where(e => !string.IsNullOrEmpty(e.Source)))
				start.ArgumentList.Add($"-p:ToastExt_{other.Id.Replace('.', '_').Replace('-', '_')}={Path.TrimEndingDirectorySeparator(other.Source)}{Path.DirectorySeparatorChar}");

			// Read both streams to the end before waiting, or a chatty build can
			// fill a pipe and hang. Only the first line containing "error" goes
			// into the status; the full output goes to the log.
			using var process = Process.Start(start)!;
			var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
			process.WaitForExit();
			if (process.ExitCode != 0) {
				var error = output.Split('\n').FirstOrDefault(l => l.Contains("error")) ?? output;
				Log.Error($"Editor tools of {info.Id} failed to build:\n{output}");
				SetStatus(info.Id, ExtensionState.Failed, error.Trim());
				return;
			}

			var dll = Path.Combine(outDir, assemblyName + ".dll");
			Dispatcher.UIThread.Invoke(() => Swap(info, dll));
			CleanOld(info.Id, generation);
		} catch (Exception ex) {
			Log.Error($"Editor tools of {info.Id}: {ex}");
			SetStatus(info.Id, ExtensionState.Failed, ex.Message);
		} finally {
			m_buildGate.Release();
		}
	}

	/**
	 * @brief Deletes build folders older than the previous one, folders still in use stay until next time
	 * @param id    Extension id
	 * @param keep  Generation just loaded; it and the one before it are kept
	 */
	private static void CleanOld(string id, int keep) {
		try {
			var root = Path.Combine(ProjectContext.ProjectPath, ".toast", "cache", "editor_extensions", id);
			foreach (var dir in Directory.EnumerateDirectories(root))
				if (int.TryParse(Path.GetFileName(dir), out var n) && n < keep - 1)
					Directory.Delete(dir, true);
		} catch {
			// a folder of an assembly not unloaded yet stays for next time
		}
	}

	/**
	 * @brief Unloads the old version of an extension and loads @p dll in its place
	 *
	 * Runs on the UI thread. Order: unload the old extension (its tools save
	 * their state), load the assembly from a stream (so the file isn't
	 * locked), create the IEditorExtension, call Register(), publish its asset
	 * types, restore each tool's saved state and announce the tools. Any
	 * exception unloads whatever got registered and marks the extension Failed.
	 *
	 * @param info  Extension
	 * @param dll   Freshly built assembly
	 * @mainthread
	 */
	private void Swap(ExtensionInfo info, string dll) {
		Unload(info.Id, keepStatus: true);

		// The .pdb next to the DLL isn't loaded here; stack traces from extension
		// code have no line numbers unless DebugType is embedded, which
		// EditorExtension.props sets.
		var context = new ExtensionLoadContext(dll, info.Id);
		try {
			using var stream = File.OpenRead(dll);
			var assembly = context.LoadFromStream(stream);
			var pdb = Path.ChangeExtension(dll, ".pdb");
			var type = assembly.GetTypes().FirstOrDefault(t => typeof(IEditorExtension).IsAssignableFrom(t) && !t.IsAbstract)
			           ?? throw new InvalidOperationException("The editor assembly has no IEditorExtension");
			var extension = (IEditorExtension)Activator.CreateInstance(type)!;
			var loaded = new LoadedExtension(info.Id, context, extension);
			var host = new ExtensionHost(info, loaded);
			lock (m_lock) m_extensions[info.Id] = loaded;
			extension.Register(host);
			AssetTypeRegistry.SetExtensionTypes(info.Id, loaded.AssetTypes);

			foreach (var tool in loaded.ViewportTools) ViewportToolAdded?.Invoke(tool);
			// announce first: the dock factories attach the tool and call CreateView() synchronously, so
			// the view (and whatever view model it builds) exists by the time the saved state comes back
			foreach (var tool in loaded.ToastTools) {
				ToastToolAdded?.Invoke(tool);
				if (m_savedState.Remove(StateKey(info.Id, tool.Id), out var state)) {
					try {
						tool.RestoreState(state);
					} catch (Exception ex) {
						Log.Warn($"{tool.Id}: RestoreState failed: {ex.Message}");
					}
				}
			}

			ExtensionPointsChanged?.Invoke();
			if (loaded.FieldAccessories.Count + loaded.FieldLocks.Count > 0) RaiseFieldAccessoriesChanged();
			SetStatus(info.Id, ExtensionState.Loaded, "", loaded.ViewportTools.Count + loaded.ToastTools.Count);
			Log.Info($"Editor tools of {info.Id} loaded ({loaded.ViewportTools.Count} viewport, {loaded.ToastTools.Count} toast)");
		} catch (Exception ex) {
			Log.Error($"Editor tools of {info.Id} failed to load: {ex}");
			Unload(info.Id, keepStatus: true);
			SetStatus(info.Id, ExtensionState.Failed, ex.InnerException?.Message ?? ex.Message);
		}
	}

	/**
	 * @brief Key of #m_savedState
	 * @param ext   Extension id
	 * @param tool  Tool id
	 * @return `ext/tool`
	 */
	private static string StateKey(string ext, string tool) => ext + "/" + tool;

	/**
	 * @brief Unloads one extension: tools save state and get disposed, Unregister() runs, the load context is released
	 *
	 * The assembly only really leaves memory once nothing references its
	 * types anymore. An extension that left a handler on an editor static event
	 * stays in memory (and its handler keeps running) forever.
	 *
	 * @param id          Extension id, does nothing if it isn't loaded
	 * @param keepStatus  Keep the ExtensionStatus entry, used while swapping in a new build
	 */
	public void Unload(string id, bool keepStatus = false) {
		LoadedExtension? loaded;
		lock (m_lock) {
			if (!m_extensions.Remove(id, out loaded)) return;
		}

		// Tools first, while the extension is still registered: each toast tool
		// saves its state for the next build, its placeholder detaches it, then
		// it gets Disposed(). Extension exceptions never stop the unload.
		foreach (var tool in loaded.ViewportTools) ViewportToolRemoved?.Invoke(tool);
		foreach (var tool in loaded.ToastTools) {
			try {
				if (tool.SaveState() is { } state) m_savedState[StateKey(id, tool.Id)] = state;
			} catch (Exception ex) {
				Log.Warn($"{tool.Id}: SaveState failed: {ex.Message}");
			}

			ToastToolRemoving?.Invoke(tool);
			try {
				tool.Disposed();
			} catch (Exception ex) {
				Log.Warn($"{tool.Id}: {ex.Message}");
			}
		}

		try {
			loaded.Extension.Unregister();
		} catch (Exception ex) {
			Log.Warn($"{id}: Unregister failed: {ex.Message}");
		}

		// Drop every reference into the extension's types, then ask the context to
		// unload. The GC collects it later, once nothing else holds on.
		var hadExtensionPoints = loaded.ToolbarItems.Count + loaded.SettingsPanels.Count > 0;
		var hadFieldParts = loaded.FieldAccessories.Count + loaded.FieldLocks.Count > 0;
		loaded.Clear();
		if (hadFieldParts) RaiseFieldAccessoriesChanged();
		AssetTypeRegistry.SetExtensionTypes(id, []);
		if (hadExtensionPoints) Dispatcher.UIThread.Post(() => ExtensionPointsChanged?.Invoke());
		loaded.Context.Unload();
		if (!keepStatus)
			lock (m_lock) m_status.Remove(id);
		Dispatcher.UIThread.Post(() => StatusChanged?.Invoke());
	}

	public void UnloadAll() {
		foreach (var id in LoadedIds()) Unload(id);
		lock (m_lock) {
			foreach (var watcher in m_watchers.Values) watcher.Dispose();
			m_watchers.Clear();
			foreach (var watcher in m_nativeWatchers.Values) watcher.Dispose();
			m_nativeWatchers.Clear();
			foreach (var timer in m_nativeDebounce.Values) timer.Dispose();
			m_nativeDebounce.Clear();
		}
	}

	public bool NativeHotReload { get; set; } = true;

	/**
	 * @brief Whether an extension is built from a folder the user edits, as opposed to a managed git checkout
	 *
	 * Managed checkouts live under the project's `.toast/cache`, and installed (prebuilt) extensions have no
	 * sources at all; neither changes under the user's hands, so neither is watched.
	 *
	 * @param info  Extension
	 * @return True for local folders and overrides
	 */
	private static bool IsLocalSource(ExtensionInfo info) {
		if (string.IsNullOrEmpty(info.Source) || !Directory.Exists(info.Source)) return false;
		if (!string.IsNullOrEmpty(info.Override)) return true;
		if (info.Url.StartsWith("installed:")) return false;
		var cache = ProjectContext.IsInitialized ? Path.GetFullPath(Path.Combine(ProjectContext.ProjectPath, ".toast")) : null;
		return cache is null || !Path.GetFullPath(info.Source).StartsWith(cache, StringComparison.OrdinalIgnoreCase);
	}

	/**
	 * @brief Watches an extension's native sources and recompiles it through the engine when they change
	 *
	 * Same debounce shape as the editor extension watcher, a bit longer (1.5 s) because a C++ save often
	 * touches a header and a source file in turn. Build output and other folders that tools write to are
	 * skipped, and while a watcher-started recompile runs (plus two seconds after it) changes are ignored:
	 * the `toast.format` rule rewrites sources during the build, and that mustn't start another one.
	 *
	 * @param info  Extension
	 */
	private void WatchNative(ExtensionInfo info) {
		lock (m_lock) {
			if (m_nativeWatchers.ContainsKey(info.Id)) return;
			var folder = info.Source;
			var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, EnableRaisingEvents = true };
			void Changed(object _, FileSystemEventArgs e) {
				if (!NativeHotReload || Environment.TickCount64 < Interlocked.Read(ref m_nativeQuietUntil)) return;
				var rel = Path.GetRelativePath(folder, e.FullPath).Replace('\\', '/');
				var top = rel.Split('/')[0];
				if (top is "build" or ".xmake" or ".toast" or ".git" or ".vs" or ".idea" or "editor" or "bin" or "obj" or "include") return;
				var name = Path.GetFileName(rel);
				var ext = Path.GetExtension(rel);
				var relevant = ext is ".cpp" or ".cc" or ".c" or ".hpp" or ".h" or ".inl" or ".proto" or ".toast" || name == "xmake.lua";
				if (!relevant) return;
				lock (m_lock) {
					if (m_nativeDebounce.TryGetValue(info.Id, out var old)) old.Dispose();
					m_nativeDebounce[info.Id] = new Timer(_ => RecompileNative(info.Id), null, 1500, Timeout.Infinite);
				}
			}

			watcher.Changed += Changed;
			watcher.Created += Changed;
			watcher.Deleted += Changed;
			watcher.Renamed += (s, e) => Changed(s, e);
			m_nativeWatchers[info.Id] = watcher;
		}
	}

	/**
	 * @brief Runs one watcher-triggered recompile, or adds the extension to the one that's about to run
	 *
	 * While a script is stopped at a breakpoint the recompile waits, and extensions saved meanwhile join it. A
	 * change that lands while a recompile runs is dropped rather than queued; save again once it's done.
	 *
	 * @param id  Extension id
	 */
	private void RecompileNative(string id) {
		lock (m_lock) {
			if (m_nativeDebounce.Remove(id, out var timer)) timer.Dispose();
			m_nativePending.Add(id);
			if (m_nativeBusy) return;
			m_nativeBusy = true;
		}
		ScriptDebugger.WaitUntilRunning(() =>
			Log.Info($"Sources of {id} changed, recompiling once the debugger lets go: a script is stopped at a breakpoint")).Wait();
		while (true) {
			string[] ids;
			lock (m_lock) {
				if (!ToastEngine.IsEngineReady) m_nativePending.Clear(); // the project closed while we waited
				ids = [.. m_nativePending];
				m_nativePending.Clear();
				if (ids.Length == 0) {
					m_nativeBusy = false;
					return;
				}
			}
			Interlocked.Exchange(ref m_nativeQuietUntil, long.MaxValue);
			var names = string.Join(", ", ids);
			try {
				Log.Info($"Sources of {names} changed, recompiling");
				if (!ExtensionCommands.Recompile(ids)) Log.Warn($"{names} failed to recompile, the old build keeps running");
			} catch (Exception ex) {
				Log.Error($"Recompiling {names} failed: {ex.Message}");
			} finally {
				Interlocked.Exchange(ref m_nativeQuietUntil, Environment.TickCount64 + 2000);
			}
		}
	}

	/**
	 * @brief Watches the extension's `editor/` folder and rebuilds on source changes
	 *
	 * Watchers are never removed when a single extension unloads, so editing the
	 * sources of a disabled extension's extension still triggers a (harmless)
	 * reload attempt that finds nothing to build.
	 *
	 * @param info  Extension
	 */
	private void Watch(ExtensionInfo info) {
		lock (m_lock) {
			if (m_watchers.ContainsKey(info.Id)) return;
			var folder = Path.Combine(info.Source, "editor");
			var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, EnableRaisingEvents = true };
			// Debounce: every relevant change replaces the pending timer, so a
			// save that touches several files builds once, 600 ms after the last.
			// bin/ and obj/ are skipped so an IDE build doesn't loop us.
			void Changed(object _, FileSystemEventArgs e) {
				var rel = Path.GetRelativePath(folder, e.FullPath).Replace('\\', '/');
				if (rel.StartsWith("obj/") || rel.StartsWith("bin/")) return;
				var ext = Path.GetExtension(rel);
				if (ext is not (".cs" or ".axaml" or ".csproj" or ".axaml.cs")) return;
				lock (m_lock) {
					if (m_debounce.TryGetValue(info.Id, out var old)) old.Dispose();
					m_debounce[info.Id] = new Timer(_ => _ = ReloadAsync(info.Id), null, 600, Timeout.Infinite);
				}
			}

			watcher.Changed += Changed;
			watcher.Created += Changed;
			watcher.Deleted += Changed;
			watcher.Renamed += (s, e) => Changed(s, e);
			m_watchers[info.Id] = watcher;
		}
	}

	/**
	 * @brief One live extension and everything it registered
	 * @param id       Extension id
	 * @param context  Its load context
	 * @param extension   The extension instance
	 */
	private sealed class LoadedExtension(string id, ExtensionLoadContext context, IEditorExtension extension) {
		public string Id { get; } = id;
		public ExtensionLoadContext Context { get; } = context;
		public IEditorExtension Extension { get; } = extension;
		public List<ViewportTool> ViewportTools { get; } = [];
		public List<ToastTool> ToastTools { get; } = [];
		public List<BaseAsset> AssetTypes { get; } = [];
		public Dictionary<string, Action<ToastAsset>> Openers { get; } = [];
		public List<IDynamicSchema> DynamicSchemas { get; } = [];
		public Dictionary<string, Func<editor.Workspace.HierarchyElement, Task>> Actions { get; } = [];
		public List<ToolbarItem> ToolbarItems { get; } = [];
		public List<FieldAccessory> FieldAccessories { get; } = [];
		public List<Func<IInspectorField, bool>> FieldLocks { get; } = [];
		public List<SettingsPanel> SettingsPanels { get; } = [];
		public List<(string Name, Func<GameBuild, Task> Run)> BuildSteps { get; } = [];
		public List<(string Slot, string Accepted)> Compatibility { get; } = [];

		public void Clear() {
			AssetTypes.Clear();
			Openers.Clear();
			DynamicSchemas.Clear();
			Actions.Clear();
			ToolbarItems.Clear();
			FieldAccessories.Clear();
			FieldLocks.Clear();
			SettingsPanels.Clear();
			BuildSteps.Clear();
			Compatibility.Clear();
			ViewportTools.Clear();
			ToastTools.Clear();
		}
	}

	/**
	 * @brief The IEditorHost an extension gets, every Add call only records into the LoadedExtension; the manager publishes after Register()
	 * @param info    The extension's extension
	 * @param extension  Where registrations go
	 */
	private sealed class ExtensionHost(ExtensionInfo info, LoadedExtension extension) : IEditorHost {
		public string ExtensionId => info.Id;
		public string ProjectPath => ProjectContext.IsInitialized ? ProjectContext.ProjectPath : string.Empty;
		public string ExtensionFolder => info.Source;

		/**
		 * @brief See IEditorHost.AddTool()
		 * @param tool  Tool
		 */
		public void AddTool(ViewportTool tool) => extension.ViewportTools.Add(tool);

		/**
		 * @brief See IEditorHost.AddToastTool()
		 * @param tool  Tool
		 */
		public void AddToastTool(ToastTool tool) => extension.ToastTools.Add(tool);

		/**
		 * @brief See IEditorHost.AddAssetType()
		 * @param type  Type definition
		 */
		public void AddAssetType(BaseAsset type) => extension.AssetTypes.Add(type);

		/**
		 * @brief See IEditorHost.AddEditorOpener()
		 * @param editorTool  Editor tool name
		 * @param open        Opener
		 */
		public void AddEditorOpener(string editorTool, Action<ToastAsset> open) => extension.Openers[editorTool] = open;

		/**
		 * @brief See IEditorHost.AddDynamicSchema()
		 * @param schema  Provider
		 */
		public void AddDynamicSchema(IDynamicSchema schema) => extension.DynamicSchemas.Add(schema);

		/**
		 * @brief See IEditorHost.AddEditorAction()
		 * @param id      Action id
		 * @param action  Handler
		 */
		public void AddEditorAction(string id, Func<editor.Workspace.HierarchyElement, Task> action) => extension.Actions[id] = action;

		/**
		 * @brief See IEditorHost.AddToolbarItem()
		 * @param id      Item id
		 * @param create  Factory
		 * @param order   Sort key
		 */
		public void AddToolbarItem(string id, Func<Control> create, int order = 0) => extension.ToolbarItems.Add(new ToolbarItem(info.Id, id, create, order));

		/**
		 * @brief See IEditorHost.AddFieldAccessory()
		 * @param id      Accessory id
		 * @param create  Factory
		 * @param order   Sort key
		 */
		public void AddFieldAccessory(string id, Func<IInspectorField, Control?> create, int order = 0) => extension.FieldAccessories.Add(new FieldAccessory(info.Id, id, create, order));

		/**
		 * @brief See IEditorHost.AddFieldLock()
		 * @param locked  Predicate
		 */
		public void AddFieldLock(Func<IInspectorField, bool> locked) => extension.FieldLocks.Add(locked);

		public void RefreshInspector() => Instance.RaiseFieldAccessoriesChanged();

		/**
		 * @brief See IEditorHost.AddSettingsPanel()
		 * @param pageKey  Page key
		 * @param create   Factory
		 */
		public void AddSettingsPanel(string pageKey, Func<Control> create) => extension.SettingsPanels.Add(new SettingsPanel(info.Id, pageKey, create));

		/**
		 * @brief See IEditorHost.AddBuildStep()
		 * @param name  Row text
		 * @param run   Step
		 */
		public void AddBuildStep(string name, Func<GameBuild, Task> run) => extension.BuildSteps.Add((name, run));

		/**
		 * @brief See IEditorHost.AddAssetCompatibility()
		 * @param slotType      Slot type
		 * @param acceptedType  Extra accepted type
		 */
		public void AddAssetCompatibility(string slotType, string acceptedType) => extension.Compatibility.Add((slotType, acceptedType));

		/**
		 * @brief See IEditorHost.Export()
		 * @tparam TDelegate   Delegate type
		 * @param function     Export name
		 * @param extensionId  Extension to look in; null for this one
		 * @return The delegate, or null
		 */
		public TDelegate? Export<TDelegate>(string function, string? extensionId = null) where TDelegate : Delegate {
			return NativeExports.Find<TDelegate>(extensionId ?? info.Id, function);
		}

		/**
		 * @brief See IEditorHost.OnTickThread()
		 * @tparam T    Result type
		 * @param work  Engine calls
		 * @return Result
		 */
		public T OnTickThread<T>(Func<T> work) => ToastEngine.OnTickThread(work);

		/**
		 * @brief See IEditorHost.Log()
		 * @param message  Text
		 */
		public void Log(string message) => editor.Engine.Log.Info($"[{info.Id}] {message}");

		/**
		 * @brief See IEditorHost.LogWarning()
		 * @param message  Text
		 */
		public void LogWarning(string message) => editor.Engine.Log.Warn($"[{info.Id}] {message}");
	}

	/**
	 * @brief Collectible load context for one extension build, named `editor:<id>`
	 *
	 * Shared assemblies always resolve to the editor's copies; an extension that
	 * ships its own Avalonia gets the editor's anyway. Native libraries are
	 * not handled here, so an extension's own native DLLs load the default way.
	 */
	private sealed class ExtensionLoadContext : AssemblyLoadContext {
		private readonly AssemblyDependencyResolver m_resolver;

		/**
		 * @brief Creates the context
		 * @param dll  Extension assembly
		 * @param id   Extension id, for the name
		 */
		public ExtensionLoadContext(string dll, string id) : base("editor:" + id, true) {
			m_resolver = new AssemblyDependencyResolver(dll);
		}

		/**
		 * @brief Resolves a dependency
		 * @param name  Requested assembly
		 * @return Extension-local assembly, or null to fall back to the editor's
		 */
		protected override Assembly? Load(AssemblyName name) {
			// The editor, Avalonia and friends come from the host
			if (AssemblyLoadContext.Default.Assemblies.Any(a => a.GetName().Name == name.Name)) return null;
			var path = m_resolver.ResolveAssemblyToPath(name);
			return path is null ? null : LoadFromAssemblyPath(path);
		}
	}
}

/**
 * @brief Looks up C exports of loaded extension modules, backs IEditorHost.Export()
 *
 * Unlike Ext.Get() nothing is cached, so each call costs a module lookup.
 *
 * @ingroup editor_extensions
 * @threadsafe
 */
public static class NativeExports {
	/**
	 * @brief Win32 lookup of an already-loaded module
	 * @param name  DLL file name
	 * @return Handle, or zero
	 */
	[DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern IntPtr GetModuleHandleW(string name);

	/**
	 * @brief Finds an export in the module of an extension
	 *
	 * Only finds modules the engine already loaded; it never loads one on
	 * Windows. On Linux `dlopen` of an already-open library just returns it.
	 *
	 * @tparam TDelegate   Delegate type to wrap the pointer in
	 * @param extensionId  Extension id, e.g. `com.mafia.voxels` (module `com_mafia_voxels.dll`)
	 * @param function     Export name
	 * @return The delegate, or null
	 */
	public static TDelegate? Find<TDelegate>(string extensionId, string function) where TDelegate : Delegate {
		var module = LibraryName(extensionId);
		IntPtr handle;
		if (OperatingSystem.IsWindows()) {
			handle = GetModuleHandleW(module + ".dll");
		} else if (!NativeLibrary.TryLoad("lib" + module + ".so", out handle)) {
			return null;
		}

		if (handle == IntPtr.Zero || !NativeLibrary.TryGetExport(handle, function, out var address)) return null;
		return Marshal.GetDelegateForFunctionPointer<TDelegate>(address);
	}

	/**
	 * @brief Module base name of an extension: dots and dashes become underscores
	 * @param id  Extension id
	 * @return Name without prefix or suffix
	 */
	public static string LibraryName(string id) => id.Replace('.', '_').Replace('-', '_');
}

/**
 * @brief One entry of the engine's extension list, as `toast_extensions_json()` reports it
 * @param Id                Reverse-DNS id
 * @param Name              Display name
 * @param Author            Author
 * @param Namespace         Lua and C++ namespace
 * @param Version           Installed version
 * @param Description       Description
 * @param Color             Accent color of its card in Project settings > Extensions
 * @param Icon              Icon name
 * @param Url               Where it comes from (git URL, `local:...`)
 * @param RequestedVersion  Version or range from the manifest
 * @param Commit            Checked-out commit, for git sources
 * @param Override          Local folder that replaces the source, or ""
 * @param Source            Folder the extension is built from
 * @param Install           Install folder
 * @param Required          Another extension depends on it
 * @param Loaded            Its module is loaded right now
 * @param Enabled           Not switched off by the user (missing key means true)
 * @param Error             Last build or load error, or ""
 * @param EditorOnly        Only loads in the editor
 * @return The record
 * @ingroup editor_extensions
 */
public sealed record ExtensionInfo(
	string Id,
	string Name,
	string Author,
	string Namespace,
	string Version,
	string Description,
	string Color,
	string Icon,
	string Url,
	string RequestedVersion,
	string Commit,
	string Override,
	string Source,
	string Install,
	bool Required,
	bool Loaded,
	bool Enabled,
	string Error,
	bool EditorOnly = false);

/**
 * @brief Reads the engine's extension list
 * @ingroup editor_extensions
 */
public static class ExtensionList {
	/**
	 * @brief Engine export
	 * @return JSON array of extensions, engine-owned
	 */
	[DllImport("toast_engine")]
	private static extern IntPtr toast_extensions_json();

	/**
	 * @brief Fetches and parses the list on the tick thread, missing keys read as "" or false
	 * @return Extensions; empty before the engine is ready
	 * @threadsafe
	 */
	public static List<ExtensionInfo> Read() {
		var result = new List<ExtensionInfo>();
		if (!ToastEngine.IsEngineReady) return result;
		var json = ToastEngine.OnTickThread(() => Marshal.PtrToStringUTF8(toast_extensions_json()));
		if (string.IsNullOrEmpty(json)) return result;
		using var doc = JsonDocument.Parse(json);
		foreach (var e in doc.RootElement.EnumerateArray()) {
			string S(string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
			bool B(string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
			result.Add(new ExtensionInfo(S("id"), S("name"), S("author"), S("namespace"), S("version"), S("description"), S("color"), S("icon"),
				S("url"), S("requested_version"), S("commit"), S("override"), S("source"), S("install"), B("required"), B("loaded"), !e.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False, S("error"),
				B("editor_only")));
		}

		return result;
	}

	/**
	 * @brief True for the project's own game code
	 *
	 * The engine reports the game code in `lib/` with this URL; folders listed
	 * as dependencies get absolute paths instead.
	 *
	 * @param url  ExtensionInfo.Url
	 * @return True for `local:lib`
	 */
	public static bool IsProjectOwn(string url) => url == "local:lib";
}

/**
 * @brief Changes to the project's extensions, as Project settings > Extensions issues them; every call runs on the tick thread
 * @ingroup editor_extensions
 * @threadsafe
 * @see @ref manual_extensions
 */
public static class ExtensionCommands {
	/**
	 * @brief Engine export
	 * @param url      Source URL
	 * @param version  Version or range
	 * @return Non-zero on success
	 */
	[DllImport("toast_engine", CharSet = CharSet.Ansi)]
	private static extern int toast_extensions_add([MarshalAs(UnmanagedType.LPUTF8Str)] string url, [MarshalAs(UnmanagedType.LPUTF8Str)] string version);

	/**
	 * @brief Engine export
	 * @param idOrUrl  Id or URL
	 * @return Non-zero on success
	 */
	[DllImport("toast_engine")]
	private static extern int toast_extensions_remove([MarshalAs(UnmanagedType.LPUTF8Str)] string idOrUrl);

	/**
	 * @brief Engine export
	 * @param id       Extension id
	 * @param enabled  1 or 0
	 * @return Non-zero on success
	 */
	[DllImport("toast_engine")]
	private static extern int toast_extensions_set_enabled([MarshalAs(UnmanagedType.LPUTF8Str)] string id, int enabled);

	/**
	 * @brief Engine export
	 * @param ids    Array of UTF-8 ids, or zero for all
	 * @param count  Length
	 * @return Non-zero when every build succeeded
	 */
	[DllImport("toast_engine")]
	private static extern int toast_extensions_recompile(IntPtr ids, uint count);

	/**
	 * @brief Engine export
	 * @param id      Extension id
	 * @param folder  Local folder, or "" to clear
	 * @return Non-zero on success
	 */
	[DllImport("toast_engine")]
	private static extern int toast_extensions_set_override([MarshalAs(UnmanagedType.LPUTF8Str)] string id, [MarshalAs(UnmanagedType.LPUTF8Str)] string folder);

	[DllImport("toast_engine")]
	private static extern void toast_extensions_check_updates();

	/**
	 * @brief Engine export
	 * @param id  Extension id
	 * @return Non-zero on success
	 */
	[DllImport("toast_engine")]
	private static extern int toast_extensions_update([MarshalAs(UnmanagedType.LPUTF8Str)] string id);

	/**
	 * @brief Engine export
	 * @param id  Extension id
	 */
	[DllImport("toast_engine")]
	private static extern void toast_extensions_skip_update([MarshalAs(UnmanagedType.LPUTF8Str)] string id);

	/**
	 * @brief Adds an extension to the manifest and loads it
	 * @param url      Source URL
	 * @param version  Version or range
	 * @return True on success
	 */
	public static bool Add(string url, string version) => ToastEngine.OnTickThread(() => toast_extensions_add(url, version) != 0);

	/**
	 * @brief Removes an extension from the manifest
	 * @param idOrUrl  Id or URL
	 * @return True on success
	 */
	public static bool Remove(string idOrUrl) => ToastEngine.OnTickThread(() => toast_extensions_remove(idOrUrl) != 0);

	/**
	 * @brief Switches an extension on or off
	 * @param id       Extension id
	 * @param enabled  New state
	 * @return True on success
	 */
	public static bool SetEnabled(string id, bool enabled) => ToastEngine.OnTickThread(() => toast_extensions_set_enabled(id, enabled ? 1 : 0) != 0);

	/**
	 * @brief Builds an extension from a local folder instead of its source
	 * @param id      Extension id
	 * @param folder  Folder, or "" to clear
	 * @return True on success
	 */
	public static bool SetOverride(string id, string folder) => ToastEngine.OnTickThread(() => toast_extensions_set_override(id, folder) != 0);
	public static void CheckUpdates() => ToastEngine.OnTickThread(toast_extensions_check_updates);

	/**
	 * @brief Updates one extension to its newest allowed version
	 * @param id  Extension id
	 * @return True on success
	 */
	public static bool Update(string id) => ToastEngine.OnTickThread(() => toast_extensions_update(id) != 0);

	/**
	 * @brief Hides the update currently offered for an extension
	 * @param id  Extension id
	 */
	public static void SkipUpdate(string id) => ToastEngine.OnTickThread(() => toast_extensions_skip_update(id));

	/**
	 * @brief Recompiles and hot-reloads extensions
	 * @param ids  Extension ids; empty for all
	 * @return True when every build succeeded
	 */
	public static bool Recompile(IReadOnlyList<string> ids) {
		// Marshal the ids as a C array of UTF-8 strings, freed after the call.
		return ToastEngine.OnTickThread(() => {
			if (ids.Count == 0) return toast_extensions_recompile(IntPtr.Zero, 0) != 0;
			var pointers = ids.Select(Marshal.StringToCoTaskMemUTF8).ToArray();
			var table = Marshal.AllocHGlobal(IntPtr.Size * pointers.Length);
			try {
				for (var i = 0; i < pointers.Length; i++) Marshal.WriteIntPtr(table, i * IntPtr.Size, pointers[i]);
				return toast_extensions_recompile(table, (uint)pointers.Length) != 0;
			} finally {
				Marshal.FreeHGlobal(table);
				foreach (var p in pointers) Marshal.FreeCoTaskMem(p);
			}
		});
	}
}
