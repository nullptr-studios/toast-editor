/**
 * @file DataSchemaStubGenerator.cs
 * @author Xein
 * @date 29 Sep 2026
 * @brief Keeps the Lua type stubs for data schemas (`data_schemas.d.lua`) in sync with the `.schema.json` files
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using editor.Engine;

namespace editor.Assets;

/**
 * @brief Regenerates `.toast/lua/data_schemas.d.lua` whenever a schema changes, so Lua editors autocomplete data fields
 *
 * The engine writes the file (ToastEngine.GenerateDataSchemaStubs()); this
 * class only decides when. Changes are debounced by 250 ms, and errors are
 * swallowed, so a broken schema just leaves the old stubs in place.
 *
 * @ingroup editor_assets
 * @threadsafe
 * @see @ref scripting_overview
 */
public static class DataSchemaStubGenerator {
	private const int DebounceMilliseconds = 250;

	private static readonly List<FileSystemWatcher> Watchers = [];
	private static readonly object WatchLock = new();
	private static Timer? s_debounceTimer;

	public static void StartWatching() {
		lock (WatchLock) {
			foreach (var watcher in Watchers) watcher.Dispose();
			Watchers.Clear();

			foreach (var root in ProjectContext.AllRoots
				         .Distinct(StringComparer.OrdinalIgnoreCase)) {
				if (!Directory.Exists(root)) continue;
				var watcher = new FileSystemWatcher(root, "*.schema.json") {
					IncludeSubdirectories = true,
					NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
					EnableRaisingEvents = true
				};
				watcher.Changed += OnSchemaFileChanged;
				watcher.Created += OnSchemaFileChanged;
				watcher.Deleted += OnSchemaFileChanged;
				watcher.Renamed += OnSchemaFileChanged;
				Watchers.Add(watcher);
			}
		}
	}

	public static void StopWatching() {
		lock (WatchLock) {
			s_debounceTimer?.Dispose();
			s_debounceTimer = null;
			foreach (var watcher in Watchers) watcher.Dispose();
			Watchers.Clear();
		}
	}

	/**
	 * @brief Restarts the debounce timer
	 * @param sender  Watcher
	 * @param e       Change
	 */
	private static void OnSchemaFileChanged(object sender, FileSystemEventArgs e) {
		lock (WatchLock) {
			s_debounceTimer?.Dispose();
			s_debounceTimer = new Timer(_ => {
				try {
					Generate();
				} catch {
					/* A bad schema keeps the old stubs. */
				}
			}, null, DebounceMilliseconds, Timeout.Infinite);
		}
	}

	public static void Generate() {
		if (!ProjectContext.IsInitialized || !ToastEngine.IsEngineReady) return;

		var dstDir = Path.Combine(ProjectContext.CachePath, "lua");
		Directory.CreateDirectory(dstDir);
		var dst = Path.Combine(dstDir, "data_schemas.d.lua");
		ToastEngine.GenerateDataSchemaStubs(dst);
	}
}
