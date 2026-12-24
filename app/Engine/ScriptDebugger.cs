/**
 * @file ScriptDebugger.cs
 * @author Xein
 * @date 24 Dec 2026
 * @brief The engine's debug server
 * @ingroup editor_engine
 */

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace editor.Engine;

public static partial class ScriptDebugger {
	private const string EngineLib = "toast_engine";

	public static bool Available { get; private set; }

	public static bool Attached => Available && toast_debug_client_state() != 0;

	public static bool IsStopped => Available && toast_debug_is_stopped() != 0;

	public static void Start(string projectPath) {
		try {
			var cache = Path.Combine(projectPath, ".toast", "cache");
			Directory.CreateDirectory(cache);
			Available = toast_debug_start(Path.Combine(cache, "debug.json")) != 0;
			if (!Available) Log.Warn("The debugger couldn't start, scripts can't be debugged until the project is reopened");
		} catch (EntryPointNotFoundException) {
			Log.Info("This SDK has no debugger, update it to debug scripts");
		}
	}

	public static void Stop() {
		if (!Available) return;
		Available = false;
		toast_debug_stop();
	}

	public static void ResumeAll() {
		if (Available) toast_debug_resume_all();
	}

	/**
	 * @brief Tells the debugger that a game started or stopped; either makes breakpoints work again
	 * @param playing Whether it started
	 */
	public static void SetPlaying(bool playing) {
		if (Available) toast_debug_set_playing(playing ? 1 : 0);
	}

	/**
	 * @brief Lets stopped scripts go and ignores breakpoints while @p work needs the engine to tick
	 * @param work    What to do
	 * @param playing Whether a game is running, for the debugger to go on with afterwards
	 * @return What @p work returned
	 */
	public static async Task<bool> RunWithoutStops(Func<Task<bool>> work, bool playing) {
		ResumeAll();
		try {
			return await work();
		} finally {
			SetPlaying(playing);
		}
	}

	/**
	 * @brief Waits until no script is stopped at a breakpoint
	 * @param waiting Called once if it has to wait
	 * @return Completes right away when nothing is stopped
	 */
	public static async Task WaitUntilRunning(Action waiting) {
		if (!IsStopped) return;
		waiting();
		while (IsStopped) await Task.Delay(100);
	}

	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial int toast_debug_start(string infoPath);

	[LibraryImport(EngineLib)]
	private static partial void toast_debug_stop();

	[LibraryImport(EngineLib)]
	private static partial int toast_debug_client_state();

	[LibraryImport(EngineLib)]
	private static partial int toast_debug_is_stopped();

	[LibraryImport(EngineLib)]
	private static partial void toast_debug_resume_all();

	[LibraryImport(EngineLib)]
	private static partial void toast_debug_set_playing(int playing);
}
