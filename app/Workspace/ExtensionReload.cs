/**
 * @file ExtensionReload.cs
 * @author Xein
 * @date 13 Dec 2026
 * @brief The "Reload extensions" flow (F7) and its progress loader
 * @ingroup editor_workspace
 */

// ExtensionReload.cs

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using editor.Assets;
using editor.Components.Modals;
using editor.Engine;
using editor.Extensions;

namespace editor.Workspace;

/**
 * @brief Rebuilds and hot-reloads engine extensions behind a modal loader
 *
 * The loader has three rows: stop any running game (a reload drops it anyway), run the engine reload
 * (with one sub-row per extension compile), then refresh core mounts and editor extensions. When it closes,
 * reflection and the asset database are rebuilt and the hierarchy selection is cleared, since node types
 * may have changed under it.
 * @mainthread
 * @see @ref manual_extensions
 * @ingroup editor_workspace
 */
public static class ExtensionReload {
	/**
	 * @brief Runs a reload and returns once the loader window closes
	 * @param title  Label of the main loader row, e.g. "Reload extensions"
	 * @param work   The blocking engine call (ToastEngine::ReloadGame or similar); runs on a worker thread
	 * @param builds Extensions that will compile, one progress row each
	 * @param quiet  True if whoever asked shows the errors, so there's no dialog to close
	 * @return True if @p work reported success, false with no project or no window to own the loader
	 * @code
	 * var ok = await ExtensionReload.RunAsync("Reload extensions", engine.ReloadGame, ExtensionReload.AllBuilds());
	 * @endcode
	 */
	public static async Task<bool> RunAsync(string title, Func<bool> work, IReadOnlyList<ExtensionInfo> builds, bool quiet = false) {
		if (Owner() is not { } owner || !ProjectContext.IsInitialized) return false;

		// compile rows are reserved under the main row below; EngineTaskTracker fills them as the engine
		// reports per-extension build progress
		var ok = false;
		LoaderViewModel? vm = null;
		Dictionary<string, LoaderViewModel.ExternalTask> compiles = [];
		var tasks = new List<LoaderTask> {
			LoaderTask.Do("Stop the game", async log => {
				// a reload only carries edit workspaces over, so a running game would be dropped under the
				// app's feet; stop it first, then wait two tick round trips so the engine has destroyed it
				if (!WorkspaceViewModel.AnyPlayActive) {
					// scripts also run while editing
					// one stopped there waits until the debugger resumes from a breakpoint
					await ScriptDebugger.WaitUntilRunning(() => log("Waiting for the debugger: a script is stopped at a breakpoint"));
					return;
				}
				log("Stopping play mode");
				await Dispatcher.UIThread.InvokeAsync(WorkspaceViewModel.StopAllPlay);
				await Task.Run(() => {
					ToastEngine.OnTickThread(() => { });
					ToastEngine.OnTickThread(() => { });
				});
			}),
			// engine gives builds the first 60 percent of its fraction
			LoaderTask.DoWithProgress(title, async (log, progress) => {
				void OnProgress(Proto.Events.ExtensionReloadProgress e) {
					if (e.Stage is EngineTaskTracker.StageBuild or EngineTaskTracker.StageQueued) return;
					progress(Math.Clamp((e.Fraction - 0.6) / 0.4, 0.0, 1.0));
					if (e.Message.Length > 0) log(e.Message);
				}

				ExtensionEvents.Progress += OnProgress;
				try {
					using (EngineTaskTracker.Attach(vm!, compiles)) ok = await Task.Run(work);
				} finally {
					ExtensionEvents.Progress -= OnProgress;
				}

				if (!ok) throw new InvalidOperationException("Some extensions failed to build or load");
			}),
			LoaderTask.Do("Reload the editor tools", async log => {
				await Task.Run(() => {
					ProjectContext.RefreshCoreMounts();
					EditorExtensionManager.Instance.Refresh();
				});
				// the C# half of every extension we just compiled is rebuilt too, so F7 really reloads everything
				await EditorExtensionManager.Instance.RebuildLoadedAsync(builds.Select(b => b.Id));
				log("Editor tools refreshed");
			})
		};

		vm = new LoaderViewModel(tasks) {
			OnComplete = async () => {
				ReflectionDatabase.Update();
				AssetDatabase.RebuildAssetDatabase();
				if (HierarchyViewModel.Current is { } hvm) hvm.SelectedNode = null;
				await Task.CompletedTask;
			}
		};
		var reserved = vm.Reserve(tasks[1], builds.Select(e => $"Compile {e.Name}").ToList());
		for (var i = 0; i < builds.Count; i++) compiles[builds[i].Id] = reserved[i];

		var window = new SimpleLoaderWindow(vm);
		if (quiet) vm.OnTaskError = null;
		await window.ShowDialog(owner);
		return ok;
	}

	public static IReadOnlyList<ExtensionInfo> AllBuilds() => ExtensionList.Read().Where(e => !e.EditorOnly).ToList();

	private static Window? Owner() {
		if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime) return null;
		return lifetime.Windows.FirstOrDefault(w => w.IsActive) ?? lifetime.MainWindow;
	}
}
