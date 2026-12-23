/**
 * @file EngineTaskTracker.cs
 * @author Xein
 * @date 13 Dec 2026
 * @brief Mirrors engine extension builds and startup stages into a LoaderViewModel's console
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using editor.Engine;
using Proto.Events;

namespace editor.Components.Modals;

/**
 * @brief Listens to ExtensionEvents while a loader runs and turns them into "Compile <ext>" slots and startup sub-steps
 *
 * Extension builds: the engine first announces queued extensions (stage 6, one event each, then
 * one with an empty id), and the tracker inserts a "Compile <name>" slot for each. Build output
 * (stage 0) goes to the matching slot, with ANSI codes stripped, "[ 42%]:" prefixes turned into
 * slot progress, and xmake chatter ("build ok", "checking for ...") dropped. Starting the next
 * build ends the previous one as done; stage 5 ends one as failed; any other stage ends them all.
 *
 * Startup stages (StartupProgress) become indented sub-steps with a live "finished/total - active"
 * line.
 *
 * Events can arrive on any thread; everything runs under one lock. If called on the UI thread
 * during a blocking engine call, it pumps the dispatcher at most every 50 ms so the console keeps
 * drawing. Dispose ends anything still open as "interrupted".
 *
 * @code
 * // From inside a LoaderTask.Do step (see Workspace/ExtensionReload.cs):
 * using (EngineTaskTracker.Attach(vm, compiles)) ok = await Task.Run(work);
 * @endcode
 * @threadsafe
 * @ingroup editor_components
 */
public sealed partial class EngineTaskTracker : IDisposable {
	public const int StageBuild = 0;
	public const int StageDone = 4;
	public const int StageFailed = 5;
	public const int StageQueued = 6;

	private readonly LoaderViewModel m_loader;
	private readonly List<(string Id, string Name)> m_queued = [];
	private readonly Dictionary<string, LoaderViewModel.ExternalTask> m_builds = [];
	private LoaderViewModel.ExternalTask? m_building;
	private readonly Dictionary<string, LoaderViewModel.SubTask> m_steps = [];
	private readonly Stopwatch m_pump = Stopwatch.StartNew();
	private readonly object m_lock = new();

	private bool m_planned;

	/**
	 * @brief Adopts @p reserved slots and subscribes
	 * @param loader    Target loader
	 * @param reserved  Slots made earlier with LoaderViewModel.Reserve(), by extension id
	 */
	private EngineTaskTracker(LoaderViewModel loader, IReadOnlyDictionary<string, LoaderViewModel.ExternalTask>? reserved) {
		m_loader = loader;
		if (reserved is not null)
			foreach (var (id, task) in reserved) m_builds[id] = task;
		ExtensionEvents.Progress += OnProgress;
		ExtensionEvents.Startup += OnStartup;
	}

	/**
	 * @brief Starts tracking
	 * @param loader    Target loader
	 * @param reserved  Pre-reserved slots by extension id, or null
	 * @return The tracker; dispose it when the engine work is over
	 */
	public static EngineTaskTracker Attach(LoaderViewModel loader, IReadOnlyDictionary<string, LoaderViewModel.ExternalTask>? reserved = null) =>
		new(loader, reserved);

	public void Dispose() {
		ExtensionEvents.Progress -= OnProgress;
		ExtensionEvents.Startup -= OnStartup;
		lock (m_lock) {
			EndBuilds("interrupted");
			foreach (var key in m_steps.Keys.ToArray()) FinishStep(key, "interrupted");
		}
	}

	/**
	 * @brief Routes one reload event by stage
	 * @param e  The event
	 */
	private void OnProgress(ExtensionReloadProgress e) {
		lock (m_lock) {
			// Queue announcements just collect names; the empty-id one turns them into slots.
			// Then: build events go to OnBuild, a failure with an id ends that slot, and any other
			// stage (done, or a failure of the whole reload) closes everything still open.
			if (e.Stage == StageQueued) {
				if (e.Extension.Length == 0) Reconcile();
				else if (m_queued.All(q => q.Id != e.Extension)) m_queued.Add((e.Extension, e.Message));
				return;
			}

			if (e.Stage == StageBuild && e.Extension.Length > 0) {
				OnBuild(e);
			} else if (e.Stage == StageFailed && e.Extension.Length > 0 && m_builds.Remove(e.Extension, out var failed)) {
				if (e.Message.Length > 0) m_loader.TaskLine(failed, e.Message);
				m_loader.EndTask(failed, "failed");
				if (m_building == failed) m_building = null;
			} else if (e.Stage != StageFailed || e.Extension.Length == 0) {
				EndBuilds("done");
			}

			Pump();
		}
	}

	/**
	 * @brief Handles a build start ("Building <name>") or a build output line
	 * @param e  The event
	 */
	private void OnBuild(ExtensionReloadProgress e) {
		// "Building X": make sure the queue became slots, create a slot if this one wasn't
		// queued, end the previous build (builds run one at a time) and start this one.
		if (e.Message.StartsWith("Building ", StringComparison.Ordinal)) {
			if (!m_planned) Reconcile();
			if (!m_builds.ContainsKey(e.Extension))
				m_builds[e.Extension] = m_loader.InsertTasks([$"Compile {e.Message["Building ".Length..]}"])[0];

			var task = m_builds[e.Extension];
			if (m_building is { } previous && previous != task) {
				m_loader.EndTask(previous, "done");
				foreach (var id in m_builds.Where(b => b.Value == previous).Select(b => b.Key).ToArray()) m_builds.Remove(id);
			}

			m_building = task;
			m_loader.BeginTask(task);
			return;
		}

		// Output line: strip colors, lift an xmake "[ 42%]:" prefix into progress, drop noise.
		if (!m_builds.TryGetValue(e.Extension, out var current)) return;
		var line = AnsiEscape().Replace(e.Message, "").TrimEnd();
		var percent = PercentPrefix().Match(line);
		if (percent.Success) {
			m_loader.TaskProgress(current, int.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture) / 100.0);
			line = line[percent.Length..];
		}

		if (Keep(line)) m_loader.TaskLine(current, line);
	}

	private void Reconcile() {
		m_planned = true;
		foreach (var (id, task) in m_builds.ToArray()) {
			if (m_queued.Any(q => q.Id == id) || task == m_building) continue;
			m_loader.EndTask(task, "skipped");
			m_builds.Remove(id);
		}

		var extra = m_queued.Where(q => !m_builds.ContainsKey(q.Id)).ToList();
		var tasks = m_loader.InsertTasks(extra.Select(q => $"Compile {q.Name}").ToList());
		for (var i = 0; i < extra.Count; i++) m_builds[extra[i].Id] = tasks[i];
		m_queued.Clear();
	}

	/**
	 * @brief Ends the running build with @p outcome and the rest as skipped (or @p outcome if it isn't "done"), then
	 * resets for the next reload
	 * @param outcome  Result word
	 */
	private void EndBuilds(string outcome) {
		if (m_building is { } running) m_loader.EndTask(running, outcome);
		foreach (var task in m_builds.Values.Where(t => t != m_building)) m_loader.EndTask(task, outcome == "done" ? "skipped" : outcome);
		m_building = null;
		m_builds.Clear();
		m_queued.Clear();
		m_planned = false;
	}

	/**
	 * @brief Shows engine startup stages as sub-steps; a new title finishes the previous ones
	 * @param e  The event
	 */
	private void OnStartup(StartupProgress e) {
		lock (m_lock) {
			if (e.Ended) {
				foreach (var key in m_steps.Keys.ToArray()) FinishStep(key, "done");
				return;
			}

			var id = e.Title;
			foreach (var key in m_steps.Keys.Where(k => k != id).ToArray()) FinishStep(key, "done");
			if (!m_steps.TryGetValue(id, out var task)) {
				task = m_loader.BeginSubTask(e.Title);
				m_steps[id] = task;
			}

			var progress = e.Total > 0 ? $"{e.Finished}/{e.Total}" : $"{e.Finished}";
			var active = string.Join(", ", e.Active);
			m_loader.SubTaskLine(task, $"{progress}{(active.Length > 0 ? " - " + active : "")}", live: true);
			Pump();
		}
	}

	/**
	 * @param line  Cleaned build line
	 * @return False for empty lines and xmake's routine messages
	 */
	private static bool Keep(string line) {
		if (line.Length == 0) return false;
		return !(line.StartsWith("build ok", StringComparison.Ordinal) || line.StartsWith("installing ", StringComparison.Ordinal) ||
		         line is "install ok!" or "create ok!" || line.StartsWith("compile_commands.json", StringComparison.Ordinal) ||
		         line.StartsWith("checking for ", StringComparison.Ordinal));
	}

	[GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
	private static partial Regex AnsiEscape();

	[GeneratedRegex(@"^\[\s*(\d+)%\]:\s*")]
	private static partial Regex PercentPrefix();

	/**
	 * @brief Ends a startup sub-step if open
	 * @param key      Step title
	 * @param outcome  Result word
	 */
	private void FinishStep(string key, string outcome) {
		if (!m_steps.Remove(key, out var task)) return;
		m_loader.EndSubTask(task, outcome);
	}

	private void Pump() {
		if (m_pump.ElapsedMilliseconds < 50 || !Dispatcher.UIThread.CheckAccess()) return;
		m_pump.Restart();
		Dispatcher.UIThread.RunJobs();
	}
}
