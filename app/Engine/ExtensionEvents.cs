/**
 * @file ExtensionEvents.cs
 * @author Xein
 * @date 08 Dec 2026
 * @brief Editor-wide listener for extension lifecycle events: reload progress, startup progress, missing node types, updates
 * @ingroup editor_engine
 */

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using editor.Assets;
using editor.Components.Modals;
using editor.Extensions;
using Lucide.Avalonia;
using Proto.Events;

namespace editor.Engine;

/**
 * @brief Owns the one Listener that turns engine extension events into C# events and modal prompts
 *
 * Started in two steps by ToastEngine's constructor. StartEarly() runs just
 * before `toast_init()` so the start window can show build progress while
 * extensions compile. Start() runs after the main window exists and adds the
 * subscriptions that need it: re-syncing after a hot reload, the "Missing
 * node types" prompt and the "Extension update" prompt.
 *
 * #Progress and #Startup fire on the engine's tick thread (or whatever
 * thread `toast_init()` runs on during startup); #Changed fires on the UI
 * thread.
 *
 * @ingroup editor_engine
 */
public static class ExtensionEvents {
	private static Listener? s_listener;
	private static bool s_started;
	private static readonly SemaphoreSlim PromptLock = new(1, 1);
	private static readonly HashSet<string> Reported = [];
	private static readonly HashSet<string> Offered = [];

	public static event Action<ExtensionReloadProgress>? Progress;

	public static event Action<StartupProgress>? Startup;

	public static event Action? Changed;

	[MemberNotNull(nameof(s_listener))]
	public static void StartEarly() {
		if (s_listener is not null) return;
		s_listener = new Listener();
		s_listener.Subscribe<ExtensionReloadProgress>(e => Progress?.Invoke(e));
		s_listener.Subscribe<StartupProgress>(e => Startup?.Invoke(e));
	}

	/**
	 * @brief Adds the UI subscriptions
	 *
	 * On `ExtensionsChanged` (a hot reload finished) it re-sends the window
	 * state, because a reloaded renderer starts out believing it's focused,
	 * re-reads reflection, asks for a hierarchy refresh and remounts `core://`
	 * folders. Every reload ends here, also the ones a source file watcher
	 * starts without going through ExtensionReload.
	 */
	public static void Start() {
		if (s_started) return;
		s_started = true;
		StartEarly();
		s_listener.SubscribeOnUiThread<ExtensionsChanged>(changed => {
			ToastEngine.ReapplyWindowState();
			ReflectionDatabase.Update();
			Events.Send(new RequestHierarchyUpdate());
			var refresh = Task.Run(() => ProjectContext.RefreshCoreMounts());
			_ = refresh.ContinueWith(_ => Dispatcher.UIThread.Post(() => Changed?.Invoke()));
		});
		s_listener.SubscribeOnUiThread<MissingNodeTypes>(e => _ = PromptMissing(e));
		s_listener.SubscribeOnUiThread<ExtensionUpdateAvailable>(e => _ = PromptUpdate(e));
	}

	public static void Stop() {
		s_listener?.Dispose();
		s_listener = null;
		s_started = false;
		Reported.Clear();
		Offered.Clear();
	}

	/**
	 * @brief Tells the user a loaded scene has nodes of types no loaded extension provides
	 *
	 * Those nodes were loaded as plain nodes with their data kept, so nothing
	 * is lost on save. Only new type and extension pairs are listed.
	 *
	 * @param e  Event from the engine
	 * @return Task that ends when the modal closes
	 */
	private static async Task PromptMissing(MissingNodeTypes e) {
		var fresh = e.Missing.Where(m => Reported.Add($"{m.Type}|{m.Extension}")).ToList();
		if (fresh.Count == 0 || App.MainWindow is not { } owner) return;

		var lines = fresh.Select(m => m.Extension.Length > 0
			? $"  {m.Type} ×{m.Count}: provided by {m.Extension}"
			: $"  {m.Type} ×{m.Count}: no extension of the project provides it");
		var message = "These nodes have a type no loaded extension provides. They were loaded as plain nodes with their data kept, " +
		              "and saving writes them back exactly as they were.\n\n" + string.Join("\n", lines) +
		              "\n\nAdd or enable the extension in Project settings > Extensions to get them back.";

		await PromptLock.WaitAsync();
		try {
			await new MessageModal(new ModalConfig("Missing node types", message, ModalButtons.OkOnly, LucideIconKind.TriangleAlert))
				.ShowDialog<bool?>(owner);
		} finally {
			PromptLock.Release();
		}
	}

	/**
	 * @brief Offers an extension update, update rebuilds it through ExtensionReload; Skip records the skip in the engine
	 * @param e  Event from the engine's update check
	 * @return Task that ends after the update or skip
	 */
	private static async Task PromptUpdate(ExtensionUpdateAvailable e) {
		if (!Offered.Add($"{e.Id}|{e.Latest}") || App.MainWindow is not { } owner) return;

		var message = $"{e.Name} ({e.Version}) has a newer version ({Short(e.Current)} → {Short(e.Latest)})";
		bool? answer;
		await PromptLock.WaitAsync();
		try {
			answer = await new MessageModal(new ModalConfig("Extension update", message, ModalButtons.OkCancel,
				LucideIconKind.Download, OkLabel: "Update", CancelLabel: "Skip")).ShowDialog<bool?>(owner);
		} finally {
			PromptLock.Release();
		}

		if (answer == true) {
			// the same loader as every other extension change so the rebuild shows its progress
			var builds = ExtensionList.Read().Where(i => i.Id == e.Id).ToList();
			var ok = await Workspace.ExtensionReload.RunAsync($"Update {e.Name}", () => ExtensionCommands.Update(e.Id), builds);
			if (!ok) Log.Error($"Could not update {e.Name}, see the logs");
		} else {
			await Task.Run(() => ExtensionCommands.SkipUpdate(e.Id));
		}
	}

	/**
	 * @brief First 8 characters of a commit hash
	 * @param commit  Full hash
	 * @return Short hash
	 */
	private static string Short(string commit) => commit.Length > 8 ? commit[..8] : commit;
}
