/**
 * @file LoaderTask.cs
 * @author Xein
 * @date 19 Jun 2026
 * @brief The steps a loader window runs: a process, an async action, or an async action with progress
 * @ingroup editor_components
 */

using System;
using System.Threading.Tasks;

namespace editor.Components.Modals;

/**
 * @brief One step for LoaderViewModel, made through the static factories
 *
 * - `Run(label, exe, args)` runs a program in the project folder; a non-zero exit fails the step
 *   with the last output line and stderr as the message.
 * - `Do(label, action)` awaits `action(log)`.
 * - `DoWithProgress(label, action)` awaits `action(log, progress)`, progress being 0..1 of this step.
 *
 * The log and progress callbacks can be called from any thread.
 *
 * @code
 * var tasks = new[] {
 *     LoaderTask.Run("Build engine", "xmake", "build -y"),
 *     LoaderTask.Do("Scan assets", async log => { log("scanning"); await ScanAsync(); }),
 *     LoaderTask.DoWithProgress("Import", async (log, progress) => { progress(0.5); await Task.Delay(10); }),
 * };
 * @endcode
 * @param Label Name shown in the console header, "> [2/5] Label"
 * @return The task (doxygen reads positional records as functions)
 * @ingroup editor_components
 */
public abstract record LoaderTask(string Label) {
	// Doxygen reads a positional record with a body as a function, so these factories don't get
	// their own entries; the summary is in the block above.
	// Run(label, exe, args): runs the program in the project folder; a non-zero exit fails the step.
	public static LoaderTask Run(string label, string exe, string args) {
		return new ProcessTask(label, exe, args);
	}

	// Do(label, action): action gets a log callback that is safe to call from any thread.
	public static LoaderTask Do(string label, Func<Action<string>, Task> action) {
		return new ActionTask(label, action);
	}

	// DoWithProgress(label, action): action gets log and progress (0..1) callbacks.
	public static LoaderTask DoWithProgress(string label, Func<Action<string>, Action<double>, Task> action) {
		return new ActionTaskWithProgress(label, action);
	}
}

// The three concrete steps are internal. Doxygen can't parse `record X(...) : Base(...);` (it
// reads the base call as a constructor initializer list), so they're kept out of the docs.
// Runs an external program. Made by LoaderTask.Run().
internal sealed record ProcessTask(string Label, string Exe, string Args) : LoaderTask(Label);

// Runs an async action with a log callback. Made by LoaderTask.Do().
internal sealed record ActionTask(string Label, Func<Action<string>, Task> Action) : LoaderTask(Label);

// Runs an async action with log and progress callbacks. Made by LoaderTask.DoWithProgress().
internal sealed record ActionTaskWithProgress(
	string Label,
	Func<Action<string>, Action<double>, Task> Action) : LoaderTask(Label);

/**
 * @brief Throw from a step to fail it with a clean message; other exceptions are wrapped in one
 * @ingroup editor_components
 */
public sealed class LoaderTaskException : Exception {
	/**
	 * @param label    Step name, used in the title
	 * @param message  Shown in the error dialog
	 * @param inner    Cause, if any
	 */
	public LoaderTaskException(string label, string message, Exception? inner = null)
		: base(message, inner) {
		Title = $"Task {label} failed";
	}

	public string Title { get; }
}
