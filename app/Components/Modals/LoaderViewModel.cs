/**
 * @file LoaderViewModel.cs
 * @author Xein
 * @date 06 Jun 2026
 * @brief Runs a list of LoaderTask steps in order, feeding a console and a progress bar
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using editor.Assets;
using editor.Engine;

namespace editor.Components.Modals;

/**
 * @brief View model behind SimpleLoaderWindow and SplashLoaderWindow: runs steps, prints a console, tracks progress
 *
 * Lifecycle: construct with the steps, give it to a loader window (which sets OnClose and
 * OnTaskError), optionally set OnComplete, and the window calls StartAsync() once it's open. Each
 * step prints a header "> [i/n] Label", its output, and a blank line. A failing step prints
 * "error: ..." and shows the error dialog, then the next step runs anyway. After the last step,
 * OnComplete runs, then OnClose.
 *
 * Steps can announce extra work that shows up in the count: Reserve() and InsertTasks() add
 * ExternalTask slots (used when the engine reports its own jobs, see EngineTaskTracker), and
 * BeginSubTask() prints an indented sub-step inside the current step without changing the count.
 * Progress is done/total * 100, with the running step's own fraction added in.
 *
 * Threading: steps run off the UI thread. Every public method that touches the console or progress
 * can be called from any thread; it marshals to the UI thread itself.
 * @ingroup editor_components
 */
public partial class LoaderViewModel : ViewModelBase {
	private readonly List<LoaderTask> m_tasks;
	private bool m_hasLiveLine;
	private readonly List<object> m_order;
	private int m_done;
	private int m_current = -1;
	private readonly List<Header> m_headers = [];
	private Header? m_currentHeader;
	private readonly StringBuilder m_taskOutput = new();
	[ObservableProperty] private bool m_isRunning;
	[ObservableProperty] private double m_progress;

	public LoaderViewModel(IEnumerable<LoaderTask> tasks) {
		m_tasks = [.. tasks];
		m_order = [.. m_tasks];
	}

	/**
	 * @brief A printed "> [i/n] label" line and the slot it numbers
	 * @ingroup editor_components
	 */
	private sealed class Header {
		public required int Line;
		public required object Slot;
		public required string Label;
	}

	/**
	 * @brief A unit of work that appears in the count and console but isn't one of the given steps
	 *
	 * Created by Reserve() or InsertTasks(); driven with BeginTask(), TaskLine(), TaskProgress() and
	 * EndTask(). Calls after EndTask() are ignored.
	 * @ingroup editor_components
	 */
	public sealed class ExternalTask {
		internal ExternalTask(string label) { Label = label; }
		public string Label { get; }
		internal bool Started { get; set; }
		internal bool Ended { get; set; }
		internal StringBuilder Output { get; } = new();
		internal Stopwatch Time { get; } = new();
	}

	private int Total => m_order.Count;

	/**
	 * @param slot  A LoaderTask or ExternalTask
	 * @return Its position in m_order by reference, or -1
	 */
	private int IndexOf(object slot) {
		for (var i = 0; i < m_order.Count; i++)
			if (ReferenceEquals(m_order[i], slot)) return i;
		return -1;
	}

	/**
	 * @brief Adds external slots ahead of @p owner before the run starts, so the count is right from the first header
	 * @param owner Step that will drive them; appended at the end if it isn't in the list
	 * @param labels One label per slot
	 * @return The new slots
	 * @mainthread Call before StartAsync().
	 */
	public IReadOnlyList<ExternalTask> Reserve(LoaderTask owner, IReadOnlyList<string> labels) {
		var tasks = labels.Select(l => new ExternalTask(l)).ToList();
		var at = IndexOf(owner);
		if (at < 0) at = m_order.Count;
		m_order.InsertRange(at, tasks);
		return tasks;
	}

	/**
	 * @brief Adds external slots ahead of the running step while it runs; all "[i/n]" headers are renumbered
	 * @param labels One label per slot
	 * @return The new slots, usable at once (the insert itself may land on the UI thread a moment later)
	 * @threadsafe
	 */
	public IReadOnlyList<ExternalTask> InsertTasks(IReadOnlyList<string> labels) {
		var tasks = labels.Select(l => new ExternalTask(l)).ToList();
		if (tasks.Count == 0) return tasks;
		OnUi(() => {
			// Insert just before the running step so it's numbered after them. If the running step
			// has only printed its header so far, take that header back; EndTask() reprints it once
			// the new slots are done, so the console reads in order.
			var at = m_current >= 0 && m_current < m_tasks.Count ? IndexOf(m_tasks[m_current]) : m_order.Count;
			m_order.InsertRange(at, tasks);
			// the running task comes back once they end
			if (m_currentHeader is { } header && header.Line == ConsoleLines.Count - 1 && !m_hasLiveLine) {
				ConsoleLines.RemoveAt(header.Line);
				m_headers.Remove(header);
				m_currentHeader = null;
			}

			Renumber();
			Progress = (double)m_done / Total * 100.0;
		});
		return tasks;
	}

	/**
	 * @brief Prints the slot's header and starts its timer, repeated calls are ignored
	 * @param task  The slot
	 * @threadsafe
	 */
	public void BeginTask(ExternalTask task) {
		OnUi(() => {
			if (task.Started) return;
			Start(task);
			task.Time.Start();
		});
	}

	/**
	 * @brief Moves @p task ahead of any earlier slot that hasn't started (external tasks start in whatever order the
	 * engine runs them), then prints its header
	 * @param task  The slot
	 */
	private void Start(ExternalTask task) {
		var at = IndexOf(task);
		for (var i = 0; i < at; i++) {
			if (m_order[i] is not ExternalTask { Started: false }) continue;
			m_order.RemoveAt(at);
			m_order.Insert(i, task);
			break;
		}

		task.Started = true;
		AddHeader(task, task.Label);
	}

	/**
	 * @brief Prints a line for an external slot
	 * @param task  The slot
	 * @param line  Text
	 * @param live  Replace the previous live line instead of adding one
	 * @threadsafe
	 */
	public void TaskLine(ExternalTask task, string line, bool live = false) {
		if (!live) lock (task.Output) task.Output.AppendLine(line);
		Emit(line, live);
	}

	/**
	 * @brief Sets progress to the finished slots plus @p fraction of this one
	 * @param task      The slot
	 * @param fraction  0..1
	 * @threadsafe
	 */
	public void TaskProgress(ExternalTask task, double fraction) {
		OnUi(() => {
			if (task.Ended) return;
			Progress = (m_done + Math.Clamp(fraction, 0.0, 1.0)) / Total * 100.0;
		});
	}

	/**
	 * @brief Finishes an external slot: prints "<outcome> in 1.2 s", logs its output, advances progress
	 *
	 * A slot that never began is started first so it still gets a header. If this was the last external slot ahead of the
	 * running step, that step's header is printed again so its remaining output sits under it.
	 * @param task     The slot
	 * @param outcome  Word such as "done" or "failed"
	 * @threadsafe
	 */
	public void EndTask(ExternalTask task, string outcome) {
		OnUi(() => {
			if (task.Ended) return;
			if (!task.Started) Start(task);

			task.Ended = true;
			task.Time.Stop();
			var summary = $"{outcome} in {task.Time.Elapsed.TotalSeconds:0.0} s";
			string output;
			lock (task.Output) {
				task.Output.AppendLine(summary);
				output = task.Output.ToString();
			}

			Emit(summary, false);
			Emit("", false);
			Log.TraceDetails(task.Label, output);
			m_done++;
			Progress = (double)m_done / Total * 100.0;
			// the task that started them goes on
			if (m_currentHeader is null && m_current >= 0 && m_current < m_tasks.Count && !WaitsForExternal(m_tasks[m_current]))
				m_currentHeader = AddHeader(m_tasks[m_current], m_tasks[m_current].Label);
		});
	}

	/**
	 * @param task  A step
	 * @return True if an unfinished external slot sits before it
	 */
	private bool WaitsForExternal(LoaderTask task) {
		var at = IndexOf(task);
		for (var i = 0; i < at; i++)
			if (m_order[i] is ExternalTask { Ended: false }) return true;
		return false;
	}

	/**
	 * @brief An indented sub-step inside the running step; it doesn't change the count
	 * @ingroup editor_components
	 */
	public sealed class SubTask {
		internal SubTask(string label) { Label = label; }
		public string Label { get; }
		internal StringBuilder Output { get; } = new();
		internal Stopwatch Time { get; } = Stopwatch.StartNew();
	}

	/**
	 * @brief Prints "  > label"
	 * @param label  Sub-step name
	 * @return Handle for SubTaskLine() and EndSubTask()
	 * @threadsafe
	 */
	public SubTask BeginSubTask(string label) {
		var task = new SubTask(label);
		Emit($"  > {label}", false);
		return task;
	}

	/**
	 * @brief Prints a line indented four spaces
	 * @param task  Sub-step
	 * @param line  Text
	 * @param live  Replace the previous live line
	 * @threadsafe
	 */
	public void SubTaskLine(SubTask task, string line, bool live = false) {
		if (!live) lock (task.Output) task.Output.AppendLine(line);
		Emit("    " + line, live);
	}

	/**
	 * @brief Prints "<outcome> in N s" and logs the sub-step's output
	 * @param task     Sub-step
	 * @param outcome  Result word
	 * @threadsafe
	 */
	public void EndSubTask(SubTask task, string outcome) {
		var summary = $"{outcome} in {task.Time.Elapsed.TotalSeconds:0.0} s";
		lock (task.Output) task.Output.AppendLine(summary);
		Emit("    " + summary, false);
		string output;
		lock (task.Output) output = task.Output.ToString();
		Log.TraceDetails(task.Label, output);
	}

	// fake data for the designer
	public LoaderViewModel() {
		m_tasks = [];
		m_order = [];
		ConsoleLines.Add("> [1/3] Initializing project...");
		ConsoleLines.Add("> [2/3] Loading assets...");
		ConsoleLines.Add("warning: something minor happened");
		ConsoleLines.Add("> [3/3] Finalizing...");
		m_progress = 66;
	}

	public ObservableCollection<string> ConsoleLines { get; } = [];

	public Func<Task>? OnComplete { get; set; }
	public Action? OnClose { get; set; }
	public Func<string, string, Task>? OnTaskError { get; set; }

	/**
	 * @brief Runs every step in order, then OnComplete, then OnClose
	 * @return Completes after OnClose
	 * @mainthread Starts on the UI thread; the steps' own work runs wherever they put it.
	 */
	public async Task StartAsync() {
		IsRunning = true;

		// One pass per step: print its header (unless external slots inserted ahead of it are
		// still running), yield a render so the header shows, run it, and on failure print and
		// report the error but carry on. Progress lands on whole steps between runs.
		for (var i = 0; i < m_tasks.Count; i++) {
			var task = m_tasks[i];
			m_taskOutput.Clear();
			m_current = i;
			m_currentHeader = WaitsForExternal(task) ? null : AddHeader(task, task.Label);
			await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);

			void ReportProgress(double frac) {
				Dispatcher.UIThread.Post(() => Progress = (m_done + Math.Clamp(frac, 0.0, 1.0)) / Total * 100.0);
			}

			try {
				await RunTaskAsync(task, ReportProgress);
			} catch (Exception ex) {
				var failure = ex as LoaderTaskException ?? new LoaderTaskException(task.Label, ex.Message, ex);
				AppendLine($"error: {failure.Message}");
				if (OnTaskError is not null)
					await OnTaskError(failure.Title, failure.Message);
			}

			Log.TraceDetails(task.Label, m_taskOutput.ToString());
			m_done++;
			m_currentHeader = null;
			Progress = (double)m_done / Total * 100.0;
		}

		m_current = -1;

		if (OnComplete is not null)
			try {
				await OnComplete();
			} catch (Exception ex) {
				AppendLine($"error during completion: {ex.Message}");
			}

		IsRunning = false;
		OnClose?.Invoke();
	}

	/**
	 * @brief Dispatches on the step's kind and adds a blank line after it
	 * @param task            Step
	 * @param reportProgress  Progress callback
	 * @return Completes when the step does; throws if it fails
	 */
	private async Task RunTaskAsync(LoaderTask task, Action<double> reportProgress) {
		switch (task) {
			case ActionTaskWithProgress ap: await ap.Action(AppendLine, reportProgress); break;
			case ActionTask a: await a.Action(AppendLine); break;
			case ProcessTask p: await RunProcessAsync(p.Exe, p.Args); break;
		}

		AppendLine("");
	}

	// streams stdout and stderr to the console lines as the process runs
	/**
	 * @brief Runs a program on a worker thread in the project folder
	 * @param exe   Program
	 * @param args  Arguments
	 * @return Completes on exit 0; throws with the last output line, stderr and exit code otherwise
	 */
	private Task RunProcessAsync(string exe, string args) {
		return Task.Run(() => {
			using var proc = new Process();
			proc.StartInfo = new ProcessStartInfo {
				FileName = exe,
				Arguments = args,
				WorkingDirectory = ProjectContext.IsInitialized ? ProjectContext.ProjectPath : "",
				UseShellExecute = false,
				CreateNoWindow = true
			};

			var stderr = new StringBuilder();
			var lastOut = "";

			var exitCode = TerminalReader.Run(proc, line => {
				if (line.Length > 0 && line[0] != TerminalReader.LivePrefix && !string.IsNullOrWhiteSpace(line)) lastOut = line;
				AppendLine(line);
			}, line => stderr.AppendLine(line));

			if (exitCode is 0) {
				AppendLine("exit code: 0 (success)");
				return;
			}

			// last log line + stderr, finished off with the exit code on its own line
			var detail = new StringBuilder();
			if (!string.IsNullOrWhiteSpace(lastOut)) detail.AppendLine(lastOut);
			var err = stderr.ToString().TrimEnd();
			if (err.Length > 0) detail.AppendLine(err);
			detail.Append($"(exited with code {exitCode})");

			throw new Exception(detail.ToString());
		});
	}

	// posts to the UI thread because this is called from background tasks and process callbacks
	/**
	 * @brief Prints a step line; a leading TerminalReader.LivePrefix makes it a live line, which isn't kept for the trace
	 * log
	 * @param text  Line
	 */
	private void AppendLine(string text) {
		var live = text.Length > 0 && text[0] == TerminalReader.LivePrefix;
		if (live) text = text[1..];
		else lock (m_taskOutput) m_taskOutput.AppendLine(text);
		Emit(text, live);
	}

	/**
	 * @brief Runs @p action now on the UI thread, or posts it there
	 * @param action  Work
	 */
	private static void OnUi(Action action) {
		if (Dispatcher.UIThread.CheckAccess()) action();
		else Dispatcher.UIThread.Post(action);
	}

	/**
	 * @brief Prints a header, dropping a pending live line first so the header isn't overwritten
	 * @param slot   Slot it numbers
	 * @param label  Text
	 * @return The header
	 */
	private Header AddHeader(object slot, string label) {
		if (m_hasLiveLine) {
			ConsoleLines.RemoveAt(ConsoleLines.Count - 1);
			m_hasLiveLine = false;
		}

		var header = new Header { Line = ConsoleLines.Count, Slot = slot, Label = label };
		ConsoleLines.Add(Format(header));
		m_headers.Add(header);
		return header;
	}

	/**
	 * @param header  Header
	 * @return "> [i/n] label" with the slot's current position
	 */
	private string Format(Header header) => $"> [{IndexOf(header.Slot) + 1}/{Total}] {header.Label}";

	private void Renumber() {
		foreach (var header in m_headers)
			if (header.Line < ConsoleLines.Count) ConsoleLines[header.Line] = Format(header);
	}

	/**
	 * @brief Adds a console line, or overwrites the last one if it was live
	 * @param text  Line
	 * @param live  Whether the next line should replace this one
	 */
	private void Emit(string text, bool live) {
		void Add() {
			if (m_hasLiveLine) ConsoleLines[^1] = text;
			else ConsoleLines.Add(text);
			m_hasLiveLine = live;
		}

		if (Dispatcher.UIThread.CheckAccess()) Add();
		else Dispatcher.UIThread.Post(Add);
	}
}
