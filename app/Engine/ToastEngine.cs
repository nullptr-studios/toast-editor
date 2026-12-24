/**
 * @file ToastEngine.cs
 * @author Xein
 * @date 02 Jun 2026
 * @brief Loads the engine DLL from the selected SDK, runs its tick loop on a background thread and wraps its C API
 * @ingroup editor_engine
 */

using System;
using editor.Install;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using editor.Assets;
using editor.StartWindow;
using editor.Workspace;
using Proto.Events;

namespace editor.Engine;

/**
 * @brief Header of a CPU-readback viewport frame; matches the C struct of the editor extension
 * @ingroup editor_engine
 */
[StructLayout(LayoutKind.Sequential)]
public struct ToastViewportFrame {
	public uint width;
	public uint height;
	public uint row_pitch;
	public ulong frame_id;
}

/**
 * @brief Latest GPU-shared viewport frame: which slot of the shared ring holds it
 * @ingroup editor_engine
 */
[StructLayout(LayoutKind.Sequential)]
public struct ToastViewportSharedFrame {
	public uint width;
	public uint height;
	public ulong frame_id;
	public ulong generation;
	public ulong memory_size;
	public uint slot;
	public uint slot_count;
}

/**
 * @brief OS handles of one shared slot (NT handles on Windows), imported by the compositor
 * @ingroup editor_engine
 */
[StructLayout(LayoutKind.Sequential)]
public struct ToastViewportSharedHandles {
	public IntPtr image;
	public IntPtr ready;
	public IntPtr done;
}

/**
 * @brief Raw reply of the workspace create/open exports
 * @ingroup editor_engine
 */
[StructLayout(LayoutKind.Sequential)]
public struct WorkspaceResult {
	public ulong Uid;
	public nint Name;
}

/**
 * @brief Workspace handle and name copied out of a WorkspaceResult
 * @param Uid   Workspace handle; 0 when it failed
 * @param Name  Display name, or null
 * @return The record
 * @ingroup editor_engine
 */
public readonly record struct WorkspaceInfo(ulong Uid, string? Name);

/**
 * @brief The running engine, owned by the editor for the lifetime of an open project
 *
 * Creating one does the whole project start: loads `toast_engine` from the
 * selected SDK (SdkManager.CurrentPath), points the engine at the project
 * folders, registers the editor's own extension folder, calls `toast_init()`
 * (which builds and loads every extension), loads reflection and asset
 * types, opens the main window and starts the tick thread.
 *
 * Threading is the part to get right. The engine is single-threaded from the
 * outside: `toast_tick()` runs in a loop on one background thread, and most
 * engine calls must come from that thread between two ticks. OnTickThread()
 * queues a delegate for the tick thread and blocks the caller until it ran.
 * A few exports are safe from any thread (logging, settings, events_send,
 * viewport frame copies) and are called directly.
 *
 * Dispose() unloads editor extensions, stops the tick thread, shuts the engine
 * down and updates the recent project list.
 *
 * @ingroup editor_engine
 * @see @ref arch_editor, @ref arch_ffi
 */
public partial class ToastEngine : IDisposable {
	private const string EngineLib = "toast_engine";
	private readonly CancellationTokenSource m_cancellationSource;

	private readonly IntPtr m_engineInstance;

	private readonly ManualResetEventSlim m_tickGate = new(true);
	private readonly ManualResetEventSlim m_tickIdle = new(true);

	private readonly ConcurrentQueue<TickWork> m_tickQueue = new();
	private static ToastEngine? s_instance;
	private volatile bool m_ticking;
	private volatile int m_tickThreadId;

	private readonly Task m_tickTask;

	private bool m_closeEventSent;

	static ToastEngine() {
		NativeLibrary.SetDllImportResolver(typeof(ToastEngine).Assembly, (name, _, _) => {
			if (name != EngineLib) return IntPtr.Zero;
			return NativeLibrary.Load(EngineDllPath());
		});
	}

	/**
	 * @brief Extension folders the editor brings along, not listed in the project's manifest
	 *
	 * That's the editor's own extension (the folder with `editor.toast`) plus
	 * every folder in the `TOAST_EDITOR_EXTENSIONS` environment variable,
	 * separated by the platform path separator (`;` on Windows).
	 *
	 * @return Absolute folder paths
	 */
	private static IEnumerable<string> HostExtensionFolders() {
		var found = new List<string>();
		if (Ext.EditorFolder is { } editorFolder) found.Add(editorFolder);
		var extra = Environment.GetEnvironmentVariable("TOAST_EDITOR_EXTENSIONS");
		if (!string.IsNullOrEmpty(extra))
			found.AddRange(extra.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(Path.GetFullPath));
		return found;
	}

	/**
	 * @brief Engine export; adds an extension folder that loads without being in the project manifest
	 * @param folder  Absolute path
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_extensions_add_host(string folder);

	/**
	 * @brief Engine export; lists what `toast_init()` would build, without an engine instance
	 * @param projectDir  Project folder
	 * @param cacheDir    Its `.toast/cache`
	 * @return JSON array `[{"id","name"}]`, engine-owned
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial IntPtr toast_extensions_plan(string projectDir, string cacheDir);

	/**
	 * @brief Lists the extensions that will be built when the project opens, for the start window's progress list
	 *
	 * Works before an engine exists; it only needs the DLL. Failures are logged
	 * and give an empty list.
	 *
	 * @param toastPath  `.toast` file or project folder
	 * @return Extension id and display name pairs
	 */
	public static IReadOnlyList<(string Id, string Name)> PlanBuilds(string toastPath) {
		var project = Directory.Exists(toastPath) ? toastPath : Path.GetDirectoryName(toastPath)!;
		var result = new List<(string, string)>();
		try {
			foreach (var folder in HostExtensionFolders())
				toast_extensions_add_host(folder);
			var json = Marshal.PtrToStringUTF8(toast_extensions_plan(project, Path.Combine(project, ".toast", "cache")));
			if (string.IsNullOrEmpty(json)) return result;
			using var doc = System.Text.Json.JsonDocument.Parse(json);
			foreach (var e in doc.RootElement.EnumerateArray())
				result.Add((e.GetProperty("id").GetString() ?? "", e.GetProperty("name").GetString() ?? ""));
		} catch (Exception e) {
			Log.Warn($"Could not list the builds before the engine starts: {e.Message}");
		}

		return result;
	}

	public static string SdkPath =>
		SdkManager.CurrentPath ?? throw new FileNotFoundException("No Toast Engine SDK is selected: pick one with Manage SDKs on the start screen");

	/**
	 * @brief Starts the engine for a project and opens the main window
	 *
	 * Blocks for as long as `toast_init()` takes, which includes compiling
	 * every extension of the project on a cold cache. Called from the start
	 * window's launch code. Must run on the UI thread because it creates the
	 * main window at the end.
	 *
	 * @param toastPath  `.toast` file or project folder
	 * @mainthread
	 */
	public ToastEngine(string toastPath) {
		// Phase 1: load the DLL and tell the engine where everything lives.
		// Run mode 0 is the editor (the player uses another mode); network is on.
		ProjectPath = Directory.Exists(toastPath) ? toastPath : Path.GetDirectoryName(toastPath)!;
		CorePath = Path.Combine(SdkPath, "assets");

		PrepareLogServer();

		NativeLibrary.Load(EngineDllPath());
		m_engineInstance = toast_create();

		toast_set_working_directory(
			ProjectPath,
			Path.Combine(ProjectPath, "artwork"),
			Path.Combine(ProjectPath, ".toast", "cache"),
			Path.Combine(ProjectPath, "saveData"),
			CorePath
		);
		toast_set_run_mode(0);
		toast_set_network(1);

		// editor is an extension too and loads without being written to the project
		foreach (var folder in HostExtensionFolders())
			toast_extensions_add_host(folder);

		// Phase 2: init. The early listener has to exist before toast_init() so
		// extension build progress reaches the loader while init is running.
		if (!ProjectContext.IsInitialized)
			ProjectContext.Initialize(ProjectPath, CorePath);

		ExtensionEvents.StartEarly();
		toast_init();
		// before the first tick because something can break on the init
		ScriptDebugger.Start(ProjectPath);
		// Phase 3: editor-side state that reads what init produced: settings,
		// generated Lua stubs, reflection JSON and core:// mounts. The order
		// matters; reflection feeds the asset type registry the browser uses.
		IsEngineReady = true;
		AssetBrowserSettings.Load();
		DataSchemaStubGenerator.Generate();
		// fresh projects need asset markers after engine startup
		ProjectContext.GenerateAssetTypeStubs();
		// extensions are built now so their lua definitions exist
		ProjectContext.SyncLuaDefinitions();

		ReflectionDatabase.Update();
		ProjectContext.RefreshCoreMounts();
		CreateMainWindow();

		// Phase 4: the tick loop runs on a background thread and calls
		// toast_tick() until the engine wants to close. Only after that do the
		// UI listeners and editor extensions start, since both may queue tick work.
		s_instance = this;
		m_cancellationSource = new CancellationTokenSource();
		m_tickTask = Task.Run(() => TickLoop(m_cancellationSource.Token));
		ExtensionEvents.Start();
		Extensions.EditorExtensionManager.Instance.Refresh();
		// after the listener exists so the prompts reach the editor, off the ui thread since it fetches every repo
		_ = Task.Run(Extensions.ExtensionCommands.CheckUpdates);
	}

	public static bool IsEngineReady { get; private set; }

	private static (ToastEngine Engine, Action? Then)? s_pendingDispose;

	/**
	 * @brief Disposes @p engine from the dispatcher's next turn instead of right now, then runs @p then
	 *
	 * For callers inside a window message: disposing unloads every extension library, and an extension that
	 * hooked the window can have code on the stack below the caller. If the app stops before the
	 * dispatcher gets there, Program.Main runs it through DisposePending().
	 * @param engine Engine to dispose; null just runs @p then
	 * @param then   Optional follow-up, run after the dispose
	 * @mainthread
	 */
	public static void DisposeAfterMessage(ToastEngine? engine, Action? then) {
		if (engine is null) {
			then?.Invoke();
			return;
		}
		DisposePending();
		s_pendingDispose = (engine, then);
		Avalonia.Threading.Dispatcher.UIThread.Post(DisposePending);
	}

	/**
	 * @brief Runs the dispose DisposeAfterMessage() queued, if it hasn't run yet; does nothing otherwise
	 * @mainthread
	 */
	public static void DisposePending() {
		if (s_pendingDispose is not { } pending) return;
		s_pendingDispose = null;
		pending.Engine.Dispose();
		pending.Then?.Invoke();
	}

	private static (bool Focused, bool Minimized) s_windowState = (true, false);

	/**
	 * @brief Tells the renderer whether the editor window is focused or minimized
	 *
	 * The renderer caps its frame rate in the background and stops drawing
	 * while minimized.
	 *
	 * @param focused    Main window has focus
	 * @param minimized  Main window is minimized
	 */
	public static void SetWindowState(bool focused, bool minimized) {
		s_windowState = (focused, minimized);
		if (!IsEngineReady) return;
		Ext.SetWindowState(focused, minimized);
	}

	public static void ReapplyWindowState() => SetWindowState(s_windowState.Focused, s_windowState.Minimized);

	public static bool HasViewport => IsEngineReady && Ext.HasViewport;

	public static bool DebugOverlayOwnsCursor => false;

	public static bool ConsoleOpen => IsEngineReady && toast_console_is_open() != 0;

	public string ProjectPath { get; }
	public string CorePath { get; }


	/**
	 * @brief Shuts everything down in reverse order: extensions, tick thread, engine, then the recent project list
	 *
	 * Waits for the current tick to finish. Work still queued with
	 * OnTickThread() is canceled and its callers get an
	 * OperationCanceledException.
	 *
	 * @mainthread
	 */
	public void Dispose() {
		IsEngineReady = false;
		// a script stopped at a breakpoint stops ticking
		ScriptDebugger.Stop();
		Extensions.EditorExtensionManager.Instance.UnloadAll();
		m_cancellationSource.Cancel();
		m_tickTask.Wait();
		if (ReferenceEquals(s_instance, this)) s_instance = null;
		toast_shutdown();
		toast_destroy(m_engineInstance);
		m_cancellationSource.Dispose();

		UpdateProjectListOnClose();
	}

	private void UpdateProjectListOnClose() {
		var toastFile = Directory.EnumerateFiles(ProjectPath, "*.toast").FirstOrDefault();
		if (toastFile is null) return;

		var projectList = ProjectList.LoadList();
		projectList.Upsert(toastFile);
		projectList.SaveList();
	}

	/**
	 * @brief Copies the name out of engine memory
	 * @param result  Raw reply
	 * @return Managed copy
	 */
	private static WorkspaceInfo ToInfo(WorkspaceResult result) {
		return new WorkspaceInfo(result.Uid, Marshal.PtrToStringUTF8(result.Name));
	}

	/**
	 * @brief Workspace export taking one string
	 * @param value  Argument
	 * @return Reply
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate WorkspaceResult WorkspaceString([MarshalAs(UnmanagedType.LPUTF8Str)] string value);

	/**
	 * @brief Workspace export taking two strings
	 * @param a  First
	 * @param b  Second
	 * @return Reply
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate WorkspaceResult WorkspaceTwoStrings([MarshalAs(UnmanagedType.LPUTF8Str)] string a, [MarshalAs(UnmanagedType.LPUTF8Str)] string b);

	/**
	 * @brief Workspace export taking a handle
	 * @param handle  Workspace handle
	 * @return Reply
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate WorkspaceResult WorkspaceHandle(ulong handle);

	/**
	 * @brief `toast_play_workspace`
	 * @param handle    Workspace to play
	 * @param simulate  1 for Simulate, 0 for Play
	 * @return Reply
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate WorkspaceResult PlayWorkspaceFn(ulong handle, byte simulate);

	/**
	 * @brief Creates an empty workspace of a registered type
	 * @param type  Workspace type name
	 * @return Handle and name; Uid 0 on failure
	 */
	public WorkspaceInfo CreateWorkspace(string type) {
		return OnTickThread(() => ToInfo(Ext.Get<WorkspaceString>(Ext.Editor, "toast_create_workspace")?.Invoke(type) ?? default));
	}

	/**
	 * @brief Opens a workspace editing an asset, e.g. a `.tnode` prefab
	 * @param assetUid  Asset UID
	 * @return Handle and name; Uid 0 on failure
	 */
	public WorkspaceInfo OpenWorkspace(string assetUid) {
		return OnTickThread(() => ToInfo(Ext.Get<WorkspaceString>(Ext.Editor, "toast_open_workspace")?.Invoke(assetUid) ?? default));
	}

	/**
	 * @brief Like OpenWorkspace(), but entered from inside another asset
	 * @param assetUid   Asset UID
	 * @param sourceUri  Asset it was opened from
	 * @return Handle and name
	 */
	public WorkspaceInfo OpenWorkspaceFrom(string assetUid, string sourceUri) {
		return OnTickThread(() => ToInfo(Ext.Get<WorkspaceTwoStrings>(Ext.Editor, "toast_open_workspace_from")?.Invoke(assetUid, sourceUri) ?? default));
	}

	/**
	 * @brief Starts play mode: a runtime copy of a workspace
	 * @param sourceHandle  Workspace to play
	 * @param simulate      True for Simulate, scripts see it as `PlayMode.simulate` from `init` on
	 * @return Handle of the play workspace
	 */
	public WorkspaceInfo PlayWorkspace(ulong sourceHandle, bool simulate = false) {
		return OnTickThread(() => ToInfo(Ext.Get<PlayWorkspaceFn>(Ext.Editor, "toast_play_workspace")?.Invoke(sourceHandle, simulate ? (byte)1 : (byte)0) ?? default));
	}

	/**
	 * @brief Runs @p work on the tick thread between two ticks and returns its result
	 *
	 * Blocks the caller until the work ran, so it adds up to one frame of
	 * latency. Exceptions from @p work are rethrown here with their original
	 * stack. Runs @p work inline when called from the tick thread itself or
	 * when the tick loop isn't running (before startup finished, after
	 * Dispose()).
	 *
	 * Don't call it from the UI thread while the tick thread is waiting on the
	 * UI thread (for example inside a `Dispatcher.UIThread.Invoke` from an
	 * event handler): that deadlocks.
	 *
	 * @code
	 * var count = ToastEngine.OnTickThread(() => my_native_count());
	 * @endcode
	 *
	 * @tparam T    Result type
	 * @param work  Code that calls into the engine
	 * @return What @p work returned
	 * @throws OperationCanceledException  When the engine stopped before the work ran
	 * @threadsafe
	 */
	public static T OnTickThread<T>(Func<T> work) {
		var engine = s_instance;
		if (engine is null || !engine.m_ticking || Environment.CurrentManagedThreadId == engine.m_tickThreadId) return work();

		// Queue a pair of callbacks: Run on the tick thread, or Cancel if the
		// loop ends first. Either one sets `finished`, so the wait below always
		// returns. The result and exception travel through captured locals.
		var result = default(T)!;
		Exception? failure = null;
		using var finished = new ManualResetEventSlim(false);
		engine.m_tickQueue.Enqueue(new TickWork(
			() => {
				try {
					result = work();
				} catch (Exception ex) {
					failure = ex;
				} finally {
					finished.Set();
				}
			},
			() => {
				failure = new OperationCanceledException("The engine stopped before the work could run");
				finished.Set();
			}));

		// The loop may have ended between the m_ticking check above and the
		// enqueue; its final drain would then have missed us, so cancel here.
		if (!engine.m_ticking) engine.CancelPendingTickWork();
		finished.Wait();
		if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
		return result;
	}

	/**
	 * @brief OnTickThread() for work without a result
	 * @param work  Code that calls into the engine
	 * @threadsafe
	 */
	public static void OnTickThread(Action work) {
		OnTickThread(() => {
			work();
			return true;
		});
	}

	/**
	 * @brief Like OnTickThread(), but while a script is stopped at a breakpoint it leaves the work queued and returns
	 *
	 * A stopped script holds the tick thread for as long as the user looks at it. The UI thread can't wait for that,
	 * the Stop button would freeze with it. For work nobody needs the result of.
	 * @param work  Code that calls into the engine, must not throw
	 * @threadsafe
	 */
	private static void OnTickThreadOrLater(Action work) {
		var engine = s_instance;
		if (engine is null || !engine.m_ticking || Environment.CurrentManagedThreadId == engine.m_tickThreadId) {
			work();
			return;
		}

		// not disposed
		var finished = new ManualResetEventSlim(false);
		engine.m_tickQueue.Enqueue(new TickWork(() => {
			work();
			finished.Set();
		}, finished.Set));
		if (!engine.m_ticking) engine.CancelPendingTickWork();
		while (!finished.Wait(50))
			if (ScriptDebugger.IsStopped) return;
	}

	/**
	 * @brief Queued tick-thread work
	 * @param Run     Runs the work and signals the waiter
	 * @param Cancel  Signals the waiter with a cancellation instead
	 * @return The record
	 */
	private sealed record TickWork(Action Run, Action Cancel);

	private void DrainTickQueue() {
		while (m_tickQueue.TryDequeue(out var work)) work.Run();
	}

	private void CancelPendingTickWork() {
		while (m_tickQueue.TryDequeue(out var work)) work.Cancel();
	}

	/**
	 * @brief Copies the latest CPU-readback frame into @p dst
	 * @param dst       Destination buffer
	 * @param capacity  Its size in bytes
	 * @param frame     Size and id of the frame
	 * @return 1 frame copied, 0 no frame yet (or engine not ready), -1 @p dst too small
	 * @threadsafe
	 */
	public int TryGetViewportFrame(IntPtr dst, uint capacity, out ToastViewportFrame frame) {
		frame = default;
		// late ui ticks must not call into a freed engine
		if (!IsEngineReady) return 0;
		return Ext.ViewportFrame(dst, capacity, out frame);
	}

	public void RequestViewportReadback() {
		if (IsEngineReady) Ext.ViewportReadback();
	}

	/**
	 * @brief Asks the renderer to share frames with the compositor's GPU instead of reading them back
	 * @param adapterLuid  LUID of the adapter Avalonia composites on
	 * @param adapterUuid  16-byte device UUID; any other length is passed as null
	 * @return True when the renderer agreed
	 */
	public bool EnableSharedViewport(ulong adapterLuid, byte[]? adapterUuid) {
		if (!IsEngineReady) return false;
		var uuid = adapterUuid is { Length: 16 } ? adapterUuid : null;
		return Ext.ViewportEnableShared(adapterLuid, uuid) == 1;
	}

	public void DisableSharedViewport() {
		if (IsEngineReady) Ext.ViewportDisableShared();
	}

	/**
	 * @brief Latest shared frame
	 * @param frame  Filled on success
	 * @return 1 frame, 0 none yet
	 */
	public int TryGetSharedViewportFrame(out ToastViewportSharedFrame frame) {
		frame = default;
		if (!IsEngineReady) return 0;
		return Ext.ViewportSharedFrame(out frame);
	}

	/**
	 * @brief Exports one slot's handles for import into the compositor
	 * @param generation  Ring generation
	 * @param slot        Slot index
	 * @param handles     Filled handles
	 * @return True on success
	 */
	public bool ExportSharedViewportSlot(ulong generation, uint slot, out ToastViewportSharedHandles handles) {
		handles = default;
		return IsEngineReady && Ext.ViewportExportSlot(generation, slot, out handles) == 1;
	}

	/**
	 * @brief Holds a slot while it's on screen
	 * @param generation  Ring generation
	 * @param slot        Slot index
	 * @param frameId     Frame shown
	 * @return True when held
	 */
	public bool HoldSharedViewportSlot(ulong generation, uint slot, ulong frameId) =>
		IsEngineReady && Ext.ViewportHoldSlot(generation, slot, frameId) == 1;

	/**
	 * @brief Releases a held slot
	 * @param generation  Ring generation
	 * @param slot        Slot index
	 * @param consumed    True if the frame was shown
	 */
	public void ReleaseSharedViewportSlot(ulong generation, uint slot, bool consumed) {
		if (IsEngineReady) Ext.ViewportReleaseSlot(generation, slot, consumed ? 1 : 0);
	}

	public void SignalClose() {
		if (m_closeEventSent) return;
		m_closeEventSent = true;
		Events.Send(new ExitApplication());
	}

	/**
	 * @brief Recompiles and hot-reloads every extension, then refreshes reflection, mounts and editor extensions
	 * @return False when a build failed; the engine keeps the old modules then
	 */
	public bool ReloadGame() {
		var ok = OnTickThread(() => toast_extensions_recompile(IntPtr.Zero, 0) != 0);
		ReflectionDatabase.Update();
		ProjectContext.RefreshCoreMounts();
		Extensions.EditorExtensionManager.Instance.Refresh();
		return ok;
	}

	/**
	 * @brief Path of the engine DLL in the selected SDK
	 * @return Absolute path
	 */
	private static string EngineDllPath() {
		return Path.Combine(SdkPath, SdkManager.EngineFile);
	}

	/**
	 * @brief Body of the tick thread
	 *
	 * Each round drains queued UI work, calls `toast_tick()` and then waits
	 * until the next tick is due. The loop ends when the token is canceled
	 * or `toast_should_close()` returns 1.
	 *
	 * @param token  Canceled by Dispose()
	 */
	private void TickLoop(CancellationToken token) {
		m_tickThreadId = Environment.CurrentManagedThreadId;
		m_ticking = true;
		var stopwatch = Stopwatch.StartNew();
		var nextTick = stopwatch.Elapsed;
		try {
			while (!token.IsCancellationRequested && toast_should_close() != 1) {
				m_tickGate.Wait(token);
				if (token.IsCancellationRequested) break;

				m_tickIdle.Reset();
				try {
					// UI work runs between two frames, never in the middle of one,
					// so it sees a consistent world.
					DrainTickQueue();
					toast_tick();
				} finally {
					m_tickIdle.Set();
				}

				PaceTick(stopwatch, ref nextTick, token);
			}
		} catch (OperationCanceledException) {
			// Dispose() cancels the token while the loop is on m_tickGate
		} finally {
			// Anything queued after the last drain would wait forever; cancel it.
			m_ticking = false;
			CancelPendingTickWork();
		}
	}

	/**
	 * @brief Sleeps until the next tick is due under the engine's max tick rate
	 *
	 * A rate of 0 means unlimited. Otherwise we sleep until about 1 ms before
	 * the deadline (only if more than 2 ms remain) and spin the rest, because
	 * Windows sleeps are too coarse to hit a 144 Hz deadline. When a tick ran
	 * late we resync to now instead of running several ticks back to back.
	 *
	 * @param stopwatch  Loop clock
	 * @param nextTick   Deadline of the next tick; advanced here
	 * @param token      Wakes the sleep early on shutdown
	 */
	private static void PaceTick(Stopwatch stopwatch, ref TimeSpan nextTick, CancellationToken token) {
		var maxRate = toast_max_tick_rate();
		if (maxRate == 0) {
			nextTick = stopwatch.Elapsed;
			return;
		}

		var interval = TimeSpan.FromSeconds(1.0 / maxRate);
		nextTick += interval;
		var remaining = nextTick - stopwatch.Elapsed;
		if (remaining <= TimeSpan.Zero) {
			// fell behind, resync instead of bursting to catch up
			nextTick = stopwatch.Elapsed;
			return;
		}

		if (remaining > TimeSpan.FromMilliseconds(2))
			token.WaitHandle.WaitOne(remaining - TimeSpan.FromMilliseconds(1));
		while (stopwatch.Elapsed < nextTick && !token.IsCancellationRequested) Thread.SpinWait(50);
	}

	private void CreateMainWindow() {
		var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
		desktop.MainWindow = new MainWindowView(this) {
			DataContext = new MainWindowViewModel(this)
		};
		desktop.MainWindow.Show();
	}

	/**
	 * @brief Puts the SDK's `log_server` executable next to the editor so the engine can start it
	 *
	 * Tries a symlink first, then a copy. If the copy fails too (the old one
	 * is running) the previous version stays.
	 */
	private void PrepareLogServer() {
		var appDir = AppDomain.CurrentDomain.BaseDirectory;
		var exeExtension = OperatingSystem.IsWindows() ? ".exe" : "";
		var binaryName = $"log_server{exeExtension}";

		var targetLinkPath = Path.Combine(appDir, binaryName);
		var sourceLinkPath = Path.Combine(SdkPath, binaryName);

		if (!File.Exists(sourceLinkPath)) {
			Log.Warn($"Log Server in {sourceLinkPath} not found");
			return;
		}

		try {
			if (File.Exists(targetLinkPath)) File.Delete(targetLinkPath);
			File.CreateSymbolicLink(targetLinkPath, sourceLinkPath);
		} catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) {
			// Symlinks need elevation or developer mode on Windows 11, so fall
			// back to a plain copy.
			try {
				File.Copy(sourceLinkPath, targetLinkPath, true);
			} catch (IOException) {
				Log.Error($"Couldn't copy {binaryName} to editor dir, using previous version");
			}
		}
	}

	/**
	 * @brief Engine export
	 * @return New engine instance
	 */
	[LibraryImport(EngineLib)]
	private static partial IntPtr toast_create();

	[LibraryImport(EngineLib)]
	private static partial void toast_init();

	[LibraryImport(EngineLib)]
	private static partial void toast_tick();

	/**
	 * @brief Engine export
	 * @return 1 once the engine wants to close
	 */
	[LibraryImport(EngineLib)]
	private static partial int toast_should_close();

	[LibraryImport(EngineLib)]
	private static partial void toast_shutdown();

	/**
	 * @brief Engine export
	 * @param engine  Instance from toast_create()
	 */
	[LibraryImport(EngineLib)]
	private static partial void toast_destroy(IntPtr engine);

	/**
	 * @brief Engine export
	 * @param allowed  1 lets extensions fetch from the network
	 */
	[LibraryImport(EngineLib)]
	private static partial void toast_set_network(int allowed);

	/**
	 * @brief Engine export
	 * @return 1 while the console is open
	 */
	[LibraryImport(EngineLib)]
	private static partial int toast_console_is_open();

	/**
	 * @brief Engine export
	 * @param mode  0 for the editor
	 */
	[LibraryImport(EngineLib)]
	private static partial void toast_set_run_mode(int mode);

	/**
	 * @brief Engine export
	 * @param ids    Array of UTF-8 ids, or zero for all
	 * @param count  Length of @p ids
	 * @return 1 when every build succeeded
	 */
	[LibraryImport(EngineLib)]
	private static partial int toast_extensions_recompile(IntPtr ids, uint count);

	/**
	 * @brief Engine export; sets the folders behind the virtual roots
	 * @param project   Project folder
	 * @param artworks  `artwork/`, import sources
	 * @param cache     `.toast/cache`, generated files (`cache://`)
	 * @param saved     `saveData/`, per-machine saves and settings
	 * @param core      SDK assets (`core://`)
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_set_working_directory(
		string project, string artworks, string cache, string saved, string core);

	/**
	 * @brief Editor export taking two strings
	 * @param a  First
	 * @param b  Second
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate void VoidTwoStrings([MarshalAs(UnmanagedType.LPUTF8Str)] string a, [MarshalAs(UnmanagedType.LPUTF8Str)] string b);

	/**
	 * @brief Editor export taking two strings
	 * @param a  First
	 * @param b  Second
	 * @return Native result
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate int IntTwoStrings([MarshalAs(UnmanagedType.LPUTF8Str)] string a, [MarshalAs(UnmanagedType.LPUTF8Str)] string b);

	/**
	 * @brief Editor export taking a string
	 * @param a  Argument
	 * @return Native result
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate int IntString([MarshalAs(UnmanagedType.LPUTF8Str)] string a);

	/**
	 * @brief Renames the root node stored in a prefab file
	 * @param path     Real path of the `.tnode`
	 * @param newName  New root name
	 */
	public static void RenamePrefabRoot(string path, string newName) {
		OnTickThread(() => Ext.Get<VoidTwoStrings>(Ext.Editor, "toast_rename_prefab_root")?.Invoke(path, newName));
	}

	/**
	 * @brief Writes a new prefab with one root node, does nothing without the editor extension
	 * @param path      Real path of the `.tnode`
	 * @param nodeType  Qualified node type
	 */
	public static void CreateTNode(string path, string nodeType) {
		OnTickThread(() => Ext.Get<VoidTwoStrings>(Ext.Editor, "toast_create_tnode")?.Invoke(path, nodeType));
	}

	[LibraryImport(EngineLib)]
	private static partial void toast_reload_manifest();

	public static void ReloadManifest() {
		OnTickThreadOrLater(toast_reload_manifest);
	}

	[LibraryImport(EngineLib)]
	private static partial void toast_reload_project_settings();

	/**
	 * @brief Engine export
	 * @return Tick rate cap in Hz, 0 for none
	 */
	[LibraryImport(EngineLib)]
	private static partial uint toast_max_tick_rate();

	public static void ReloadProjectSettings() {
		if (IsEngineReady) OnTickThreadOrLater(toast_reload_project_settings);
	}

	/**
	 * @brief Bakes an asset's runtime form, runs on the calling thread
	 * @param uid      Asset UID
	 * @param outPath  Output file
	 * @return True on success
	 */
	public static bool BakeAsset(string uid, string outPath) {
		return IsEngineReady && (Ext.Get<IntTwoStrings>(Ext.Editor, "toast_bake_asset")?.Invoke(uid, outPath) ?? 0) != 0;
	}

	/**
	 * @brief Writes Lua type stubs for data schemas
	 * @param outPath  Output file
	 * @return True on success
	 */
	public static bool GenerateDataSchemaStubs(string outPath) {
		return IsEngineReady && (Ext.Get<IntString>(Ext.Editor, "toast_generate_data_schema_stubs")?.Invoke(outPath) ?? 0) != 0;
	}

	/**
	 * @brief Writes Lua type stubs for asset types
	 * @param outPath  Output file
	 * @return True on success
	 */
	public static bool GenerateAssetTypeStubs(string outPath) {
		return IsEngineReady && (Ext.Get<IntString>(Ext.Editor, "toast_generate_asset_type_stubs")?.Invoke(outPath) ?? 0) != 0;
	}
}
