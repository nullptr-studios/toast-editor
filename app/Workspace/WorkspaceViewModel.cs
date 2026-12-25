/**
 * @file WorkspaceViewModel.cs
 * @author Xein
 * @date 04 Jun 2026
 * @brief One open node tab: its engine handle, toolbar state, play mode and save path
 * @ingroup editor_workspace
 */

using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using editor.Assets;
using editor.Assets.Types;
using editor.Git;
using editor.Components.Modals;
using editor.Engine;
using Proto.Events;

namespace editor.Workspace;

/**
 * @brief Viewport tool picked in the workspace toolbar
 *
 * The numeric value goes to the engine as-is in SetGizmoTool, so the order has to match the
 * viewport extension's own enum. Don't reorder it.
 * @ingroup editor_workspace
 */
public enum GizmoTool {
	Select /**< Click to pick nodes, no handles. Hotkey Q. */,
	Translate /**< Move handles. Hotkey E. */,
	Rotate /**< Rotation rings. Hotkey R. */,
	Scale /**< Scale handles. Hotkey T. */,
	Ruler /**< Click-to-measure tool drawn by RulerOverlay. Hotkey Y. */,
	VolumeFaces /**< Translate-style handles on a volume's faces. Not in the workspace toolbar; editor extensions (the voxel editor) set it. */
}
/**
 * @brief How the editor camera moves in a workspace viewport
 * @ingroup editor_workspace
 */
public enum CameraMode {
	Free /**< Fly camera: hold right mouse and use WASD/QE. */,
	Orbit /**< Orbits a pivot; the default for Node3D roots. */
}



/**
 * @brief Projection of the editor camera
 * @ingroup editor_workspace
 */
public enum CameraProjection {
	Perspective /**< Vertical field of view, objects shrink with distance. */,
	Orthographic /**< Parallel projection sized by view height in meters. */
}

/**
 * @brief Play mode of a single workspace tab
 * @ingroup editor_workspace
 */
public enum PlayState {
	Stopped /**< Editing; the play workspace doesn't exist. */,
	Playing /**< Game runs in the tab's viewport through the game camera. */,
	Simulating /**< Game runs in the tab's viewport but you keep the editor camera. */,
	PlayingExternal /**< Game runs in a separate PlayWindow; the tab shows the editor camera. */
}

/**
 * @brief One open node file (a `.tnode`) as a dockable document tab
 *
 * Every tab owns an engine-side workspace identified by #Handle. The engine holds the real
 * node tree; this class only keeps what the toolbar shows (tool, snapping, camera, debug
 * view, play state) and forwards changes as proto events through Events.Send. Hierarchy and
 * inspector panels aren't owned here: they follow whichever workspace is active, which
 * MainWindowViewModel announces with SetActiveWorkspace.
 *
 * Play mode clones the workspace on the engine side (ToastEngine::PlayWorkspace) and stores the
 * clone as #PlayHandle. The source workspace stays loaded and untouched, so stopping just
 * destroys the clone. Only one tab can be in play mode at a time; #AnyPlayActive gates the
 * others through #CanActivateTab.
 *
 * Create instances with CreateNew(), OpenFile() or OpenFileAsync(); the constructor is private.
 *
 * @mainthread Everything here runs on the Avalonia UI thread. Listeners use SubscribeOnUiThread.
 * @see @ref editor_workspace
 * @ingroup editor_workspace
 */
public partial class WorkspaceViewModel : Document, IAutosavable, IDisposable {
	private static int s_playingCount;
	private static int s_advancingCount;

	private static readonly double[] s_linearSnapSteps = [0.01, 0.05, 0.10, 0.25, 0.50, 1.0, 2.0, 5.0, 10.0];
	private static readonly double[] s_rotateSnapSteps = [1, 2, 5, 15, 30, 45, 90];
	private static readonly double[] s_cameraSpeedSteps = [0.5, 1.0, 2.0, 5.0, 10.0, 20.0, 50.0];
	private const double s_minPlaneGap = 0.01;

	public double MinFov => ToastSettings.Number("editor.camera.min_fov", 30.0);
	public double MaxFov => Math.Max(ToastSettings.Number("editor.camera.max_fov", 110.0), MinFov);
	public double MinSpeed => ToastSettings.Number("editor.camera.min_speed", 0.5);
	public double MaxSpeed => Math.Max(ToastSettings.Number("editor.camera.max_speed", 50.0), MinSpeed);
	private readonly Listener m_historyListener = new();

	private readonly Listener m_renderListener = new();

	private bool m_countedPlaying;
	private bool m_countedAdvancing;
	private bool m_disposed;
	[ObservableProperty] private bool m_gameCamera;
	[ObservableProperty] private CameraMode m_cameraMode;
	[ObservableProperty] private double m_cameraSpeed = 5.0;
	[ObservableProperty] private CameraProjection m_projection = CameraProjection.Perspective;
	[ObservableProperty] private double m_fov = 70.0;
	[ObservableProperty] private double m_orthoSize = 10.0;
	[ObservableProperty] private double m_nearPlane = 0.01;
	[ObservableProperty] private double m_farPlane = 5000.0;
	[ObservableProperty] private bool m_minecraftMode;
	[ObservableProperty] private bool m_isPaused;
	private ulong m_nextSaveRequest = 1;
	private TaskCompletionSource<WorkspaceSaveCompleted>? m_pendingSave;
	private ulong m_pendingSaveRequest;
	private bool m_loadingViewportSettings;
	private string? m_pendingRootName;

	[ObservableProperty] private PlayState m_playState;

	private PlayWindow? m_playWindow;
	[ObservableProperty] private double m_rotateSnap = ToastSettings.Number("editor.snapping.rotate_step", 30);
	[ObservableProperty] private bool m_rotateSnapEnabled = ToastSettings.Flag("editor.snapping.rotate_enabled", true);
	[ObservableProperty] private double m_scaleSnap = ToastSettings.Number("editor.snapping.scale_step", 0.10);
	[ObservableProperty] private bool m_scaleSnapEnabled = ToastSettings.Flag("editor.snapping.scale_enabled", true);
	[ObservableProperty] private double m_translateSnap = ToastSettings.Number("editor.snapping.translate_step", 0.10);

	[ObservableProperty] private bool m_translateSnapEnabled = ToastSettings.Flag("editor.snapping.translate_enabled", true);

	/**
	 * @brief Subscribes to the debug-view and history events and asks for the debug-view list
	 * @param engine Running engine, or null for design-time previews
	 */
	private WorkspaceViewModel(ToastEngine? engine = null) {
		Engine = engine;
		Title = "Unnamed Node";

		CanDrag = true;
		CanFloat = false;
		CanPin = false;

		m_renderListener.SubscribeOnUiThread<ViewportDebugViews>(SyncDebugViews);
		Events.Send(new RequestViewportDebugViews());
		editor.Engine.ExtensionEvents.Changed += OnExtensionsReloaded;
		s_stopAllRequested += OnExtensionsReloaded;
		m_historyListener.SubscribeOnUiThread<WorkspaceHistoryInitialSnapshot>(history =>
			History?.AcceptInitial(history));
		m_historyListener.SubscribeOnUiThread<WorkspaceHistoryCommitted>(history => History?.AcceptCommit(history));
		m_historyListener.SubscribeOnUiThread<WorkspaceHistorySnapshotApplied>(history =>
			History?.AcceptSnapshotApplied(history));
		m_historyListener.SubscribeOnUiThread<WorkspaceHistoryMergePrepared>(history =>
			History?.AcceptMergePrepared(history));
		m_historyListener.SubscribeOnUiThread<WorkspaceHistoryConflicts>(history => {
			if (history.WorkspaceHandle == Handle) _ = HistoryConflictWindow.ShowAsync(history);
		});
		m_historyListener.SubscribeOnUiThread<WorkspaceSaveCompleted>(OnSaveCompleted);
	}

	public ObservableCollection<ViewportDebugView> DebugViews { get; } = [];

	public ToastEngine? Engine { get; }

	public ulong Handle { get; init; }
	public WorkspaceHistoryState History { get; private set; } = null!;

	public bool PendingClose { get; set; }

	public string? BackingUri { get; private set; }
	public string? BackingAssetUid { get; private set; }

	private DateTime m_fileTime;

	public bool IsFileChanged => FileTime() != m_fileTime;

	private DateTime FileTime() => BackingUri is null ? default : File.GetLastWriteTimeUtc(ProjectContext.Resolve(BackingUri));

	public string? RootUid { get; private set; }
	public string? RootType { get; private set; }
	public GizmoTool ActiveTool { get; private set; } = GizmoTool.Select;
	public uint ActiveDebugView { get; private set; }
	public string ActiveDebugViewName => DebugViews.FirstOrDefault(v => v.Id == ActiveDebugView)?.Name ?? "View";

	public bool WorldSpace { get; private set; }

	public static bool AnyPlayActive { get; private set; }

	public static bool AnyPlayAdvancing => s_advancingCount > 0;

	public static event Action? PlayAdvancingChanged;

	private static event Action? s_stopAllRequested;

	/**
	 * @brief Stops play mode in every tab right away, without a loader
	 *
	 * An extension reload keeps only edit workspaces, so it ends any running game itself. Waiting for the
	 * user to press Stop didn't work: the reload's modal loader covers the button.
	 * @mainthread
	 */
	public static void StopAllPlay() => s_stopAllRequested?.Invoke();

	/**
	 * @brief Returns a task that finishes once no play session is advancing (all stopped or paused)
	 *
	 * Used by code that has to touch assets the running game might be reading, such as extension reloads.
	 * @return An already-completed task when nothing is playing
	 * @mainthread
	 */
	public static Task WaitUntilPlayHoldsAsync() {
		if (!AnyPlayAdvancing) return Task.CompletedTask;
		var done = new TaskCompletionSource();
		void Check() {
			if (AnyPlayAdvancing) return;
			PlayAdvancingChanged -= Check;
			done.TrySetResult();
		}
		PlayAdvancingChanged += Check;
		return done.Task;
	}

	private void UpdateAdvancing() {
		var advancing = PlayState != PlayState.Stopped && !IsPaused;
		if (advancing == m_countedAdvancing) return;
		m_countedAdvancing = advancing;
		s_advancingCount += advancing ? 1 : -1;
		PlayAdvancingChanged?.Invoke();
	}

	public ulong PlayHandle { get; private set; }

	public ulong EffectiveHandle => PlayHandle != 0 ? PlayHandle : Handle;

	public bool IsPlaying => PlayState == PlayState.Playing;
	public bool IsSimulating => PlayState == PlayState.Simulating;
	public bool IsPlayingInViewport => PlayState is PlayState.Playing or PlayState.Simulating;
	public bool IsPlayingExternal => PlayState == PlayState.PlayingExternal;
	public bool IsPlayModeActive => PlayState != PlayState.Stopped;
	public bool CanActivateTab => !AnyPlayActive || IsPlayModeActive;

	public void RefreshCanActivateTab() {
		OnPropertyChanged(nameof(CanActivateTab));
	}
	public bool CanPause => PlayState != PlayState.Stopped;
	public bool IsOrbitCamera => CameraMode == CameraMode.Orbit;

	private const double HitchSeconds = 0.05;
	private long m_lastFrameTimestamp;
	public int SmoothFrames { get; private set; }

	public void NotePresentedFrame() {
		var now = System.Diagnostics.Stopwatch.GetTimestamp();
		var gap = m_lastFrameTimestamp == 0
			? double.MaxValue
			: (now - m_lastFrameTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
		m_lastFrameTimestamp = now;
		SmoothFrames = gap <= HitchSeconds ? SmoothFrames + 1 : 0;
	}

	public bool IsAutosaveDirty => IsModified;

	/**
	 * @brief Autosave file name: `<asset uid>.tnode`, or `<root node uid>.tnode` for a never-saved tab
	 *
	 * The root-uid fallback means a crash still leaves something to recover even before the first save.
	 * Null until the hierarchy has reported the root.
	 */
	public string? AutosaveFileName => RootUid is null ? null : (BackingAssetUid ?? RootUid) + ".tnode";

	/**
	 * @brief Asks the engine to write the workspace to an autosave file
	 *
	 * Fire and forget: the engine serializes on its tick thread, and the returned task is already complete.
	 * @param virtualPath Project-virtual target path from AutosaveService::VirtualPath()
	 * @return A completed task
	 */
	public Task WriteAutosaveAsync(string virtualPath) {
		Events.Send(new WorkspaceAutosave { Handle = Handle, Path = virtualPath });
		return Task.CompletedTask;
	}

	/**
	 * @brief Leaves play mode after an extension reload
	 *
	 * The editor extension only carries edit workspaces across a reload, so the play copy is gone and
	 * its handle points at nothing. Staying in "playing" left Stop acting on a dead workspace.
	 */
	private void OnExtensionsReloaded() {
		if (m_disposed || PlayState == PlayState.Stopped) return;
		StopPlay();
	}

	public void Dispose() {
		if (m_disposed) return;
		m_disposed = true;
		StopPlay();
		m_pendingSave?.TrySetCanceled();
		m_pendingSave = null;
		if (History is not null) History.Changed -= SyncHistoryState;
		editor.Engine.ExtensionEvents.Changed -= OnExtensionsReloaded;
		s_stopAllRequested -= OnExtensionsReloaded;
		m_renderListener.Dispose();
		m_historyListener.Dispose();
		GC.SuppressFinalize(this);
	}

	/**
	 * @brief Replaces #DebugViews with the list from the viewport extension
	 *
	 * Falls back to the first view if the current one isn't offered any more (a reloaded extension may not
	 * know it).
	 * @param list The ViewportDebugViews event
	 */
	private void SyncDebugViews(ViewportDebugViews list) {
		DebugViews.Clear();
		foreach (var view in list.Views) DebugViews.Add(view);
		// a new viewport may not know the mode this one had
		if (DebugViews.Count > 0 && DebugViews.All(v => v.Id != ActiveDebugView)) ActiveDebugView = DebugViews[0].Id;
		OnPropertyChanged(nameof(ActiveDebugViewName));
	}

	/**
	 * @brief Records the root node and loads the stored camera settings for this file
	 *
	 * HierarchyViewModel calls this on every hierarchy update; it's a no-op unless the root changed. Node3D
	 * roots default to orbit mode, others to free. For an opened file this is also where the root node gets
	 * renamed to the file name.
	 * @param uid  Root node uid
	 * @param type Root node's reflected type name
	 */
	public void SetRootNode(string uid, string type) {
		if (RootUid == uid && RootType == type) return;
		RootUid = uid;
		RootType = type;
		var defaultsToOrbit = ReflectionDatabase.IsTypeOrSubtypeOf(type, "Node3D") ||
		                      type.EndsWith("::Node3D", StringComparison.Ordinal);
		var settings = ViewportSettingsStore.Load(ViewportSettingsKey!, defaultsToOrbit);
		// the slider limits come from Preferences; re-read them for each scene that opens
		OnPropertyChanged(nameof(MinFov));
		OnPropertyChanged(nameof(MaxFov));
		OnPropertyChanged(nameof(MinSpeed));
		OnPropertyChanged(nameof(MaxSpeed));
		m_loadingViewportSettings = true;
		CameraMode = settings.Mode;
		CameraSpeed = Math.Clamp(settings.Speed, MinSpeed, MaxSpeed);
		MinecraftMode = settings.Minecraft;
		Projection = settings.Projection;
		Fov = Math.Clamp(settings.Fov, MinFov, MaxFov);
		OrthoSize = Math.Clamp(settings.OrthoSize, 0.5, 500.0);
		NearPlane = Math.Max(settings.Near, 0.001);
		FarPlane = Math.Max(settings.Far, NearPlane + s_minPlaneGap);
		m_loadingViewportSettings = false;
		SendCameraSettings();
		if (m_pendingRootName is { } name) {
			m_pendingRootName = null;
			Events.Send(new NodeChangeName { Node = uid, Name = name });
		}
	}

	/**
	 * @brief Points the tab at a `.tnode` on disk
	 * @param virtualUri Project-virtual path of the file
	 * @param assetUid   Uid from the file's `.meta`
	 */
	public void BindBackingFile(string virtualUri, string assetUid) {
		BackingUri = virtualUri;
		BackingAssetUid = assetUid;
		m_fileTime = FileTime();
		SaveViewportSettings();
	}

	/**
	 * @brief Tears the tab down once the dock has decided to close it
	 *
	 * Deletes the autosave when there's nothing unsaved, clears the engine's focused node and destroys the
	 * engine workspace. The save prompt happens before this, in ConfirmCloseAsync().
	 * @return The Dock base result
	 */
	public override bool OnClose() {
		if (!IsModified) DeleteAutosaves();
		Dispose();
		Events.Send(new SetFocusedNode { Node = "" });
		Events.Send(new WorkspaceDestroy { Handle = Handle });
		return base.OnClose();
	}

	private void InitializeHistory() {
		History = new WorkspaceHistoryState(Handle);
		History.Changed += SyncHistoryState;
		History.RequestInitial();
	}

	private void SyncHistoryState() {
		IsModified = History.IsDirty;
	}

	/**
	 * @brief Finishes the in-flight save: marks history saved and refreshes the asset thumbnail
	 * @param completed Reply from the engine; replies for other tabs or older requests are ignored
	 */
	private void OnSaveCompleted(WorkspaceSaveCompleted completed) {
		if (completed.WorkspaceHandle != Handle || completed.Request != m_pendingSaveRequest) return;
		if (completed.Success) {
			History.MarkSaved(completed.Snapshot);
			NodeThumbnails.Capture(Engine, BackingAssetUid);
		}
		m_pendingSave?.TrySetResult(completed);
	}

	/**
	 * @brief Sends WorkspaceSave and waits for the matching WorkspaceSaveCompleted
	 *
	 * Only one save runs at a time per tab; a second call while one is pending returns false at once.
	 * @param target Uid of the node to serialize (the root)
	 * @param path   Project-virtual destination path
	 * @return True if the engine wrote the file; false if it failed, or if the tab closed while waiting
	 */
	private async Task<bool> SaveNativeAsync(string target, string path) {
		// a closed tab dropped its listener so save would stay disabled
		if (m_disposed || m_pendingSave is not null) return false;
		var request = m_nextSaveRequest++;
		m_pendingSaveRequest = request;
		m_pendingSave =
			new TaskCompletionSource<WorkspaceSaveCompleted>(TaskCreationOptions.RunContinuationsAsynchronously);
		Events.Send(new WorkspaceSave {
			Target = target,
			Path = path,
			WorkspaceHandle = Handle,
			Request = request
		});
		WorkspaceSaveCompleted completed;
		try {
			completed = await m_pendingSave.Task;
		} catch (OperationCanceledException) {
			// Dispose() cancels the wait when the tab or project closes before the engine answers. Letting the
			// exception out would end the process, since the Ctrl+S command rethrows on the dispatcher.
			return false;
		}
		m_pendingSave = null;
		m_pendingSaveRequest = 0;
		if (!completed.Success) return false;
		return true;
	}

	/**
	 * @brief Backs `SetToolCommand`: switches the gizmo tool and sends SetGizmoTool
	 * @param tool A GizmoTool name, e.g. `"Translate"`
	 */
	[RelayCommand]
	private void SetTool(string tool) {
		ActiveTool = Enum.Parse<GizmoTool>(tool);
		// always raise so re-clicking the checked toggle re-asserts its visual state
		OnPropertyChanged(nameof(ActiveTool));
		Events.Send(new SetGizmoTool { Tool = (uint)ActiveTool });
	}

	/**
	 * @brief Backs `SetDebugViewCommand`: picks a view mode and sends SetRenderMode
	 * @param view Entry from #DebugViews
	 */
	[RelayCommand]
	private void SetDebugView(ViewportDebugView view) {
		ActiveDebugView = view.Id;
		OnPropertyChanged(nameof(ActiveDebugView));
		OnPropertyChanged(nameof(ActiveDebugViewName));
		Events.Send(new SetRenderMode { Mode = ActiveDebugView });
	}

	/**
	 * @brief Backs `SetSpaceCommand`: switches gizmos between world and local space
	 * @param space `"World"` or `"Local"`; anything else means local
	 */
	[RelayCommand]
	private void SetSpace(string space) {
		WorldSpace = space == "World";
		OnPropertyChanged(nameof(WorldSpace));
		Events.Send(new SetCoordinateSpace { World = WorldSpace });
	}

	/**
	 * @brief Backs `StepTranslateSnapCommand`: moves the translate snap one preset up or down
	 * @param direction `"1"` or `"-1"`
	 */
	[RelayCommand]
	private void StepTranslateSnap(string direction) {
		TranslateSnap = Step(s_linearSnapSteps, TranslateSnap, int.Parse(direction, CultureInfo.InvariantCulture));
	}

	/**
	 * @brief Backs `StepRotateSnapCommand`: moves the rotate snap one preset up or down
	 * @param direction `"1"` or `"-1"`
	 */
	[RelayCommand]
	private void StepRotateSnap(string direction) {
		RotateSnap = Step(s_rotateSnapSteps, RotateSnap, int.Parse(direction, CultureInfo.InvariantCulture));
	}

	/**
	 * @brief Backs `StepScaleSnapCommand`: moves the scale snap one preset up or down
	 * @param direction `"1"` or `"-1"`
	 */
	[RelayCommand]
	private void StepScaleSnap(string direction) {
		ScaleSnap = Step(s_linearSnapSteps, ScaleSnap, int.Parse(direction, CultureInfo.InvariantCulture));
	}

	/**
	 * @brief Returns the preset next to @p current, clamped to the ends of the list
	 *
	 * A value that isn't one of the presets (say, typed into settings) restarts from the first preset.
	 * @param steps     Ascending preset list
	 * @param current   Current value
	 * @param direction +1 or -1
	 * @return The neighboring preset
	 */
	private static double Step(double[] steps, double current, int direction) {
		var index = Array.FindIndex(steps, v => Math.Abs(v - current) < 0.0001);
		if (index < 0) {
			// Off the preset grid (the speed slider is continuous): go to the next preset in that direction.
			return direction > 0
				? steps.FirstOrDefault(v => v > current, steps[^1])
				: steps.LastOrDefault(v => v < current, steps[0]);
		}
		index = Math.Clamp(index + direction, 0, steps.Length - 1);
		return steps[index];
	}

	/**
	 * @brief Backs `SetEditorCameraModeCommand` from the camera dropdown
	 * @param mode `"Free"` or `"Orbit"`
	 */
	[RelayCommand]
	private void SetEditorCameraMode(string mode) {
		CameraMode = Enum.Parse<CameraMode>(mode);
		OnPropertyChanged(nameof(CameraMode));
		OnPropertyChanged(nameof(IsOrbitCamera));
	}

	/**
	 * @brief Steps camera speed by one preset per wheel notch while flying
	 * @param delta Wheel delta; only the sign matters
	 */
	public void StepCameraSpeedFromWheel(double delta) {
		if (Math.Abs(delta) < double.Epsilon) return;
		CameraSpeed = Math.Clamp(Step(s_cameraSpeedSteps, CameraSpeed, delta > 0 ? 1 : -1), MinSpeed, MaxSpeed);
	}

	partial void OnCameraModeChanged(CameraMode value) {
		OnPropertyChanged(nameof(IsOrbitCamera));
		SaveAndSendCameraSettings();
	}

	/**
	 * @brief Backs `SetCameraProjectionCommand` from the camera flyout
	 * @param projection `"Perspective"` or `"Orthographic"`
	 */
	[RelayCommand]
	private void SetCameraProjection(string projection) {
		Projection = Enum.Parse<CameraProjection>(projection);
	}

	partial void OnProjectionChanged(CameraProjection value) {
		OnPropertyChanged(nameof(IsPerspective));
		OnPropertyChanged(nameof(IsOrthographic));
		SaveAndSendCameraSettings();
	}

	public bool IsPerspective => Projection == CameraProjection.Perspective;

	public bool IsOrthographic => Projection == CameraProjection.Orthographic;

	partial void OnFovChanged(double value) {
		SaveAndSendCameraSettings();
	}

	partial void OnOrthoSizeChanged(double value) {
		SaveAndSendCameraSettings();
	}

	partial void OnNearPlaneChanged(double value) {
		if (!double.IsFinite(value) || value < 0.001) {
			NearPlane = double.IsFinite(value) ? 0.001 : 0.01;
			return;
		}
		if (FarPlane < value + s_minPlaneGap) FarPlane = value + s_minPlaneGap;
		SaveAndSendCameraSettings();
	}

	partial void OnFarPlaneChanged(double value) {
		if (!double.IsFinite(value) || value < NearPlane + s_minPlaneGap) {
			FarPlane = NearPlane + s_minPlaneGap;
			return;
		}
		SaveAndSendCameraSettings();
	}

	partial void OnCameraSpeedChanged(double value) {
		SaveAndSendCameraSettings();
	}

	partial void OnMinecraftModeChanged(bool value) {
		SaveAndSendCameraSettings();
	}

	private void SaveAndSendCameraSettings() {
		if (m_loadingViewportSettings) return;
		SaveViewportSettings();
		SendCameraSettings();
	}

	private string? ViewportSettingsKey => RootUid is null ? null : BackingAssetUid ?? RootUid;

	private void SaveViewportSettings() {
		if (m_loadingViewportSettings || ViewportSettingsKey is not { } key) return;
		ViewportSettingsStore.Save(key, new ViewportSettings(CameraMode, CameraSpeed, MinecraftMode, Projection, Fov, OrthoSize, NearPlane, FarPlane));
	}

	private void SendCameraSettings() {
		Events.Send(new SetEditorCameraSettings {
			Mode = CameraMode == CameraMode.Orbit
				? SetEditorCameraSettings.Types.Mode.Orbit
				: SetEditorCameraSettings.Types.Mode.Free,
			WorkspaceHandle = EffectiveHandle,
			Speed = (float)CameraSpeed,
			HorizontalMovement = MinecraftMode,
			Projection = Projection == CameraProjection.Orthographic
				? SetEditorCameraSettings.Types.Projection.Orthographic
				: SetEditorCameraSettings.Types.Projection.Perspective,
			Fov = (float)Fov,
			NearPlane = (float)NearPlane,
			FarPlane = (float)FarPlane,
			OrthoHeight = (float)OrthoSize
		});
	}

	partial void OnTranslateSnapEnabledChanged(bool value) {
		SendSnapping(0, value, m_translateSnap);
	}

	partial void OnRotateSnapEnabledChanged(bool value) {
		SendSnapping(1, value, m_rotateSnap);
	}

	partial void OnScaleSnapEnabledChanged(bool value) {
		SendSnapping(2, value, m_scaleSnap);
	}

	partial void OnTranslateSnapChanged(double value) {
		SendSnapping(0, m_translateSnapEnabled, value);
	}

	partial void OnRotateSnapChanged(double value) {
		SendSnapping(1, m_rotateSnapEnabled, value);
	}

	partial void OnScaleSnapChanged(double value) {
		SendSnapping(2, m_scaleSnapEnabled, value);
	}

	/**
	 * @brief Sends SetSnapping; snapping is global in the engine, not per workspace
	 * @param kind    0 translate, 1 rotate, 2 scale
	 * @param enabled Whether that snap is on
	 * @param value   Step size
	 */
	private static void SendSnapping(uint kind, bool enabled, double value) {
		Events.Send(new SetSnapping { Kind = kind, Enabled = enabled, Value = (float)value });
	}

	/**
	 * @brief Re-sends tool, view mode, space and snapping to the engine
	 *
	 * Those settings are global on the engine side, so switching tabs (or getting focus back from a
	 * detached window) has to push this tab's toolbar state again.
	 */
	public void ResendViewState() {
		Events.Send(new SetGizmoTool { Tool = (uint)ActiveTool });
		Events.Send(new SetRenderMode { Mode = ActiveDebugView });
		Events.Send(new SetCoordinateSpace { World = WorldSpace });
		SendSnapping(0, TranslateSnapEnabled, TranslateSnap);
		SendSnapping(1, RotateSnapEnabled, RotateSnap);
		SendSnapping(2, ScaleSnapEnabled, ScaleSnap);
	}

	partial void OnGameCameraChanged(bool value) {
		Events.Send(new SetCameraMode { Game = value });
	}

	/**
	 * @brief Sets the game-camera toggle and always tells the engine, even if the value didn't change
	 *
	 * The newly active workspace starts on its own camera even when the toggle already shows the requested
	 * one, so skipping the event would leave the button and the viewport out of sync.
	 * @param value True for the game camera
	 */
	private void SetGameCamera(bool value) {
		if (GameCamera == value) Events.Send(new SetCameraMode { Game = value });
		else GameCamera = value;
	}

	public static event Action? PlayModeChanged;

	/**
	 * @brief Generated-property hook: refreshes derived properties, commands and the global play counters
	 *
	 * Also calls ToastSettings::Restore(), so settings tweaked while playing snap back.
	 * @param value New state
	 */
	partial void OnPlayStateChanged(PlayState value) {
		ToastSettings.Restore();

		OnPropertyChanged(nameof(IsPlaying));
		OnPropertyChanged(nameof(IsSimulating));
		OnPropertyChanged(nameof(IsPlayingInViewport));
		OnPropertyChanged(nameof(IsPlayingExternal));
		OnPropertyChanged(nameof(IsPlayModeActive));
		OnPropertyChanged(nameof(CanPause));
		TogglePlayCommand.NotifyCanExecuteChanged();
		ToggleSimulateCommand.NotifyCanExecuteChanged();
		TogglePlayExternalCommand.NotifyCanExecuteChanged();

		UpdateAdvancing();

		var playing = value != PlayState.Stopped;
		if (playing == m_countedPlaying) return;
		m_countedPlaying = playing;
		s_playingCount += playing ? 1 : -1;
		AnyPlayActive = s_playingCount > 0;
		PlayModeChanged?.Invoke();
	}

	partial void OnIsPausedChanged(bool value) {
		ToastSettings.Restore();
		UpdateAdvancing();
		if (PlayHandle != 0) Events.Send(new WorkspacePause { Handle = PlayHandle, Paused = value });
		TogglePlayCommand.NotifyCanExecuteChanged();
		ToggleSimulateCommand.NotifyCanExecuteChanged();
		TogglePlayExternalCommand.NotifyCanExecuteChanged();
	}

	/**
	 * @brief A play button works when stopped, or to stop its own mode; paused blocks all three
	 * @param mode The mode the button starts
	 * @return Whether the button is enabled
	 */
	private bool CanToggle(PlayState mode) {
		return !IsPaused && (PlayState == PlayState.Stopped || PlayState == mode);
	}

	private bool CanTogglePlay() {
		return CanToggle(PlayState.Playing);
	}

	private bool CanToggleSimulate() {
		return CanToggle(PlayState.Simulating);
	}

	private bool CanTogglePlayExternal() {
		return CanToggle(PlayState.PlayingExternal);
	}

	[RelayCommand(CanExecute = nameof(CanTogglePlay))]
	private async Task TogglePlay() {
		if (PlayState == PlayState.Stopped) await WithLoader("Starting play mode", () => StartPlay(PlayState.Playing));
		else await StopPlayWithLoader();
	}

	[RelayCommand(CanExecute = nameof(CanToggleSimulate))]
	private async Task ToggleSimulate() {
		if (PlayState == PlayState.Stopped) await WithLoader("Starting play mode", () => StartPlay(PlayState.Simulating));
		else await StopPlayWithLoader();
	}

	[RelayCommand(CanExecute = nameof(CanTogglePlayExternal))]
	private async Task TogglePlayExternal() {
		if (PlayState == PlayState.Stopped) await WithLoader("Starting play mode", () => StartPlay(PlayState.PlayingExternal));
		else await StopPlayWithLoader();
	}

	/**
	 * @brief Writes an autosave, clones the workspace for play and switches the panels to the clone
	 *
	 * Order matters: the focused node is cleared while the source workspace is still active, then
	 * SetActiveWorkspace moves hierarchy and inspector to the clone. If the engine refuses (uid 0) nothing
	 * changes.
	 * @param mode Playing, Simulating or PlayingExternal
	 * @return Completes when play mode is running
	 */
	private async Task StartPlay(PlayState mode) {
		if (Engine is null) return;

		// keep an autosave before going into game mode
		if (IsAutosaveDirty && AutosaveFileName is { } name) {
			var virtualPath = AutosaveService.VirtualPath(name);
			Directory.CreateDirectory(Path.GetDirectoryName(ProjectContext.Resolve(virtualPath))!);
			await WriteAutosaveAsync(virtualPath);
		}

		var engine = Engine;
		// init may have a breakpoint so we put it before the workspace exists
		ScriptDebugger.SetPlaying(true);
		var res = await Task.Run(() => engine.PlayWorkspace(Handle, mode == PlayState.Simulating));
		if (res.Uid == 0) {
			ScriptDebugger.SetPlaying(false);
			return;
		}
		PlayHandle = res.Uid;
		OnPropertyChanged(nameof(EffectiveHandle));
		SendCameraSettings();

		// clear focus while this workspace is still the active one
		Events.Send(new SetFocusedNode { Node = "" });

		// hierarchy and inspector follow the active workspace
		Events.Send(new SetActiveWorkspace { Handle = PlayHandle });
		SetGameCamera(mode != PlayState.Simulating);
		PlayState = mode;

		if (mode == PlayState.PlayingExternal) {
			m_playWindow = new PlayWindow { DataContext = this };
			m_playWindow.Closed += OnPlayWindowClosed;
			m_playWindow.Show();
		}
	}

	/**
	 * @brief Leaves play mode right away: closes the play window and destroys the play clone
	 *
	 * Doesn't wait for the engine. Use StopPlayWithLoader() from UI paths so the user sees a loader while the
	 * tick thread tears the clone down.
	 */
	public void StopPlay() {
		if (PlayState == PlayState.Stopped) return;

		if (m_playWindow is { } window) {
			m_playWindow = null;
			window.Closed -= OnPlayWindowClosed;
			window.Close();
		}

		// we stop the stick when a breakpoint happens
		ScriptDebugger.ResumeAll();
		Events.Send(new SetFocusedNode { Node = "" });
		Events.Send(new WorkspaceDestroy { Handle = PlayHandle });
		PlayHandle = 0;
		OnPropertyChanged(nameof(EffectiveHandle));
		SendCameraSettings();
		IsPaused = false;
		PlayState = PlayState.Stopped;

		// the source workspace was never closed
		Events.Send(new SetActiveWorkspace { Handle = Handle });
		SetGameCamera(false);

		_ = Task.Run(() => {
			try {
				WaitTwoTicks();
			} catch (OperationCanceledException) {
				return; // the editor is closing
			}
			if (!AnyPlayActive) ScriptDebugger.SetPlaying(false);
		});
	}

	private static void WaitTwoTicks() {
		ToastEngine.OnTickThread(() => { });
		ToastEngine.OnTickThread(() => { });
	}

	/**
	 * @brief Closing the play window by hand behaves like pressing stop
	 * @param sender The PlayWindow
	 * @param e      Unused
	 */
	private async void OnPlayWindowClosed(object? sender, EventArgs e) {
		m_playWindow = null;
		await StopPlayWithLoader();
	}

	/**
	 * @brief Stops play mode behind a "Stopping play mode" loader
	 *
	 * The engine destroys the play workspace on the tick thread and may wait for game jobs, so we wait two
	 * tick round trips: WorkspaceDestroy is handled between them.
	 * @return Completes after the engine has dropped the clone
	 */
	private async Task StopPlayWithLoader() {
		if (PlayState == PlayState.Stopped) return;
		StopPlay();
		await WithLoader("Stopping play mode", () => Task.Run(WaitTwoTicks));
	}

	/**
	 * @brief Runs @p work inside a modal SplashLoaderWindow, or directly if there's no main window yet
	 * @param label Text shown on the loader
	 * @param work  The work to await
	 * @return Completes when the work does
	 */
	private static async Task WithLoader(string label, Func<Task> work) {
		if (App.MainWindow is not { } owner) {
			await work();
			return;
		}
		await new SplashLoaderWindow(new LoaderViewModel([LoaderTask.Do(label, _ => work())])).ShowDialog(owner);
	}

	/**
	 * @brief Shows the Save / Don't Save / Cancel dialog if the tab has changes
	 *
	 * "Don't Save" also deletes the autosave, since the user just said they don't want those changes.
	 * @return True if the caller should go ahead and close the tab
	 */
	public async Task<bool> ConfirmCloseAsync() {
		if (!IsModified) return true;

		var result = await App.Modals.ShowSaveChanges(Title ?? "Unnamed Node");

		switch (result) {
			case SaveChangesResult.Cancel:
				return false;
			case SaveChangesResult.Save:
				return await ScriptDebugger.RunWithoutStops(() => Save(closing: true), AnyPlayActive);
			default:
				DeleteAutosaves(); // discarded changes -> the autosave is unwanted too
				return true;
		}
	}

	/**
	 * @brief Saves to #BackingUri (Ctrl+S), or asks for a path if the tab was never saved
	 *
	 * Checks the git lock first via GitLockGuard: a file locked by someone else offers Save As, Discard or
	 * Cancel. Before writing, the root node is renamed to the file name, so the root always matches its file.
	 * @param closing True when called from the close prompt; skips reopening the tab afterwards
	 * @return True when the file was written (or the user discarded on a locked file)
	 */
	public async Task<bool> Save(bool closing = false) {
		if (RootUid is null) return false;

		if (BackingUri is null) return await SaveAs(closing); // no path yet -> prompt the user

		switch (await GitLockGuard.CheckSaveAsync(ProjectContext.Resolve(BackingUri))) {
			case LockedSaveChoice.Cancel:
				return false;
			case LockedSaveChoice.SaveAs:
				return await SaveAs(closing);
			case LockedSaveChoice.Discard:
				DeleteAutosaves();
				if (!closing) MainWindowViewModel.Current?.ReopenWorkspaceFromDisk(this);
				return true;
		}

		Events.Send(new NodeChangeName { Node = RootUid, Name = Path.GetFileNameWithoutExtension(BackingUri) });
		if (!await SaveNativeAsync(RootUid, BackingUri)) return false;
		m_fileTime = FileTime();
		MetaFile.Touch(BackingUri);
		DeleteAutosaves();
		return true;
	}

	/**
	 * @brief Asks for a path (Ctrl+Shift+S), creates the `.tnode` and its `.meta`, and saves there
	 *
	 * The engine only writes into an existing file, so we create an empty one first, write a fresh uid into
	 * the `.meta`, rebuild the asset database and send ReloadAssetsManifest. After a successful save the tab
	 * takes the git lock and is reopened from disk, so it gets the new asset uid.
	 * @param closing True when called from the close prompt; skips the reopen
	 * @return False if the user canceled the file dialog or the save failed
	 */
	public async Task<bool> SaveAs(bool closing = false) {
		if (RootUid is null) return false;

		var virtualPath = await App.Modals.ShowSaveFile(Title ?? "Unnamed Node");
		if (virtualPath is null) return false;

		var realPath = ProjectContext.Resolve(virtualPath);

		Directory.CreateDirectory(Path.GetDirectoryName(realPath)!);
		// engine needs the file to exist on disk before it will write to it
		File.WriteAllBytes(realPath, Array.Empty<byte>());

		var uid = UidGenerator.Generate();
		MetaFile.Write(realPath,
			new MetaHeader { Uid = uid, Type = AssetTypeRegistry.ByExtension(".tnode")?.Type ?? "node" });
		AssetDatabase.RebuildAssetDatabase();

		Events.Send(new ReloadAssetsManifest());
		Events.Send(new NodeChangeName { Node = RootUid, Name = Path.GetFileNameWithoutExtension(virtualPath) });
		if (!await SaveNativeAsync(RootUid, virtualPath)) return false;

		BackingUri = virtualPath;
		BackingAssetUid = uid;
		DeleteAutosaves();
		ProjectContext.RaiseAssetsChanged();
		await GitLockGuard.LockOnOpenAsync(realPath); // saving takes the lock
		if (!closing) MainWindowViewModel.Current?.ReopenWorkspaceFromDisk(this);
		return true;
	}

	public void DeleteAutosaves() {
		AutosaveService.Delete(BackingAssetUid, ".tnode");
		AutosaveService.Delete(RootUid, ".tnode");
	}

	/**
	 * @brief Creates an empty, unsaved workspace with a root node of @p nodeType
	 *
	 * Blocks on the tick thread (ToastEngine::CreateWorkspace). The tab starts dirty.
	 * @param engine   Running engine
	 * @param nodeType Reflected type for the root, e.g. `toast::Node3D`
	 * @return The new tab, or null if the engine couldn't create the workspace
	 * @code
	 * if (WorkspaceViewModel.CreateNew(engine, "toast::Node3D") is { } ws) dockFactory.AddWorkspace(ws);
	 * @endcode
	 */
	public static WorkspaceViewModel? CreateNew(ToastEngine engine, string nodeType) {
		var res = engine.CreateWorkspace(nodeType);
		if (res.Uid == 0) return null;
		var ws = new WorkspaceViewModel(engine) {
			Handle = res.Uid,
			Title = res.Name ?? "Unnamed Node",
			Id = $"Workspace_{res.Uid}"
		};
		ws.InitializeHistory();
		ws.History.MarkUnsaved();
		return ws;
	}

	/**
	 * @brief Opens an existing `.tnode` by asset uid; the engine deserializes it on its side
	 *
	 * Blocks the calling thread until the tick thread has loaded the file. Prefer OpenFileAsync() from UI code.
	 * @param engine             Running engine
	 * @param assetUid           Uid from the file's `.meta`
	 * @param virtualPath        Project-virtual path, kept as #BackingUri
	 * @param recoverVirtualPath Autosave to load the content from instead; the tab then starts dirty
	 * @return The tab, or null if the engine couldn't open the file
	 */
	public static WorkspaceViewModel? OpenFile(
		ToastEngine engine, string assetUid, string virtualPath, string? recoverVirtualPath = null) {
		return Create(engine, RequestOpen(engine, assetUid, recoverVirtualPath), assetUid, virtualPath, recoverVirtualPath);
	}

	/**
	 * @brief OpenFile() with the engine call moved off the UI thread
	 * @param engine             Running engine
	 * @param assetUid           Uid from the file's `.meta`
	 * @param virtualPath        Project-virtual path
	 * @param recoverVirtualPath Optional autosave to restore from
	 * @return The tab, or null on failure; continues on the caller's context
	 */
	public static async Task<WorkspaceViewModel?> OpenFileAsync(
		ToastEngine engine, string assetUid, string virtualPath, string? recoverVirtualPath = null) {
		var res = await Task.Run(() => RequestOpen(engine, assetUid, recoverVirtualPath));
		return Create(engine, res, assetUid, virtualPath, recoverVirtualPath);
	}

	/**
	 * @brief Calls toast_open_workspace or toast_open_workspace_from on the tick thread
	 * @param engine             Running engine
	 * @param assetUid           File to open
	 * @param recoverVirtualPath Autosave to load instead, or null
	 * @return The engine's answer; uid 0 means failure
	 */
	private static WorkspaceInfo RequestOpen(ToastEngine engine, string assetUid, string? recoverVirtualPath) {
		return recoverVirtualPath is null
			? engine.OpenWorkspace(assetUid)
			: engine.OpenWorkspaceFrom(assetUid, recoverVirtualPath);
	}

	/**
	 * @brief Builds the tab for an opened workspace and starts its history
	 * @param engine             Running engine
	 * @param res                Engine answer from RequestOpen()
	 * @param assetUid           File's asset uid
	 * @param virtualPath        File's project-virtual path
	 * @param recoverVirtualPath Non-null marks the tab unsaved
	 * @return The tab, or null when @p res has uid 0
	 */
	private static WorkspaceViewModel? Create(
		ToastEngine engine, WorkspaceInfo res, string assetUid, string virtualPath, string? recoverVirtualPath) {
		if (res.Uid == 0) return null;
		var ws = new WorkspaceViewModel(engine) {
			Handle = res.Uid,
			Title = res.Name ?? "Unnamed Node",
			Id = $"Workspace_{res.Uid}"
		};
		ws.BindBackingFile(virtualPath, assetUid);
		ws.m_pendingRootName = Path.GetFileNameWithoutExtension(virtualPath);
		ws.InitializeHistory();
		if (recoverVirtualPath is not null) ws.History.MarkUnsaved();
		return ws;
	}
}
