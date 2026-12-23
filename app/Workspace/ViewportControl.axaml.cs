/**
 * @file ViewportControl.axaml.cs
 * @author Xein
 * @date 04 Jun 2026
 * @brief The scene viewport control: shows the engine's frames and forwards mouse, keyboard and trackpad input to it
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using editor.Engine;
using Proto.Events;

namespace editor.Workspace;

/**
 * @brief Shows the engine's rendered frame for one scene tab and passes input back as proto events
 *
 * Frames come in through SharedViewportPresenter (GPU texture sharing) when it works, otherwise by
 * copying pixels into a bitmap every frame (forced with the environment variable
 * TOAST_VIEWPORT_READBACK=1, and used automatically when a graphics debugger is attached). If the
 * project has no renderer, a "This project does not have a renderer" notice shows instead.
 *
 * Editor camera (edit mode, or play mode with the editor camera):
 * | Input | Action |
 * |---|---|
 * | hold right mouse | fly mode: mouse looks around, cursor hidden and kept in the viewport |
 * | W A S D | move (Q/E down/up while flying) |
 * | Shift | move faster |
 * | wheel while flying | change fly speed |
 * | wheel | zoom in orbit mode; otherwise forwarded to the engine |
 * | Ctrl+wheel, pinch | zoom |
 * | two-finger scroll | pan (precision trackpads, via TrackpadBridge on Windows) |
 *
 * Gizmo drags (edit mode): a left press keeps the pointer captured until its release, so a drag that
 * leaves the viewport keeps going, unclamped, and a release anywhere ends it. Shift and Ctrl changes
 * during that press reach the engine, which uses them for precision dragging and flipping snapping.
 *
 * Game input (play mode): click the viewport to give the game the keyboard and mouse. If the game
 * locks the mouse, the cursor hides and stays captured; press the backtick key to get it back (a hint says
 * so for 2 s). F12 asks for a GPU frame capture when RenderDoc or Nsight is attached and opens the console otherwise. Ctrl+V pastes clipboard text into
 * the game. Ctrl/Cmd shortcuts still go to the editor unless the game holds input.
 * @mainthread
 * @see SharedViewportPresenter, ViewportFocus, PlayModeShortcuts
 * @ingroup editor_workspace
 */
public partial class ViewportControl : UserControl {
	private const int ActionReleased = 0;
	private const int ActionPressed = 1;

	private const int ScancodeMask = 1 << 30; // SDLK_SCANCODE_MASK

	private const double TrackpadNotchEpsilon = 1e-3;

	private const double PanScale = 40.0;
	private const float PinchZoomScale = 100f;
	private const float WheelZoomScale = 20f;
	private static readonly bool s_forceViewportReadback =
		Environment.GetEnvironmentVariable("TOAST_VIEWPORT_READBACK") == "1";

	public static readonly StyledProperty<bool> PlayModeProperty =
		AvaloniaProperty.Register<ViewportControl, bool>(nameof(PlayMode));

	public static readonly StyledProperty<bool> DetachedProperty =
		AvaloniaProperty.Register<ViewportControl, bool>(nameof(Detached));

	public static readonly StyledProperty<bool> ViewOnlyProperty =
		AvaloniaProperty.Register<ViewportControl, bool>(nameof(ViewOnly));

	private static readonly PropertyInfo? s_cursorImpl =
		typeof(Cursor).GetProperty("PlatformImpl", BindingFlags.NonPublic | BindingFlags.Instance);

	private static readonly MethodInfo? s_setCursor =
		typeof(ITopLevelImpl).GetMethod(
			"SetCursor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
	private static IntPtr s_x11Display;
	private static bool s_x11DisplayChecked;

	private ulong m_trackpadHandle;
	private int m_trackpadX = int.MinValue, m_trackpadY, m_trackpadW, m_trackpadH;

	/** @var m_trackpadY
	 * Top of the rectangle given to the trackpad bridge.
	 */
	/** @var m_trackpadW
	 * Width of the rectangle given to the trackpad bridge.
	 */
	/** @var m_trackpadH
	 * Height of the rectangle given to the trackpad bridge.
	 */
	private WriteableBitmap? m_bitmap;
	private SharedViewportPresenter? m_shared;
	private ToastEngine? m_engine;
	private Listener? m_listener;

	private bool m_captured;
	private bool m_gameInput;
	private bool m_overlayCursor;
	private readonly HashSet<int> m_heldButtons = [];
	private readonly HashSet<Key> m_heldKeys = [];
	private bool m_mouseLockRequested;
	private Point m_lockPoint;
	private Point m_lockVirtual;
	private Point m_lastPointerPoint;
	private Point? m_lastSentMouse;

	private CancellationTokenSource? m_hintCts;
	private Transitions? m_hintTransitions;
	private ulong m_lastFrameId;
	private double m_lastScale;

	// editor fly camera: RMB-drag in edit mode
	private bool m_editorFlyActive;
	private Point m_lastFlyPoint;
	private bool m_flyForward, m_flyBack, m_flyLeft, m_flyRight, m_flyUp, m_flyDown, m_flyBoost;

	/** @var m_flyBack
	 * S held.
	 */
	/** @var m_flyLeft
	 * A held.
	 */
	/** @var m_flyRight
	 * D held.
	 */
	/** @var m_flyUp
	 * E held while flying.
	 */
	/** @var m_flyDown
	 * Q held while flying.
	 */
	/** @var m_flyBoost
	 * Shift held.
	 */
	private bool m_gizmoPress;
	private IPointer? m_pointer;
	private int m_surfaceH;

	private int m_surfaceW;

	private bool m_frameLoopActive;

	private TopLevel? m_topLevel;
	private bool m_wasVisible;

	public ViewportControl() {
		InitializeComponent();

		Focusable = true;
		AddHandler(KeyDownEvent, OnSwallowedAlt, RoutingStrategies.Bubble, handledEventsToo: true);
		AddHandler(KeyUpEvent, OnSwallowedAlt, RoutingStrategies.Bubble, handledEventsToo: true);
		Surface.PointerCaptureLost += OnSurfaceCaptureLost;
		AttachedToVisualTree += OnAttached;
		DetachedFromVisualTree += OnDetached;
		LostFocus += OnLostFocus;
		GotFocus += OnGotFocus;
		PointerTouchPadGestureMagnify += OnTouchpadMagnify;
	}

	public bool PlayMode {
		get => GetValue(PlayModeProperty);
		set => SetValue(PlayModeProperty, value);
	}

	public bool Detached {
		get => GetValue(DetachedProperty);
		set => SetValue(DetachedProperty, value);
	}

	public bool ViewOnly {
		get => GetValue(ViewOnlyProperty);
		set => SetValue(ViewOnlyProperty, value);
	}

	private bool OwnsEngineFrame {
		get {
			var handle = (DataContext as WorkspaceViewModel)?.EffectiveHandle ?? 0;
			return Detached
				? handle != 0 && ViewportFocus.DetachedOwner == handle
				: ViewportFocus.DetachedOwner == 0;
		}
	}

	private static readonly HashSet<ViewportControl> s_attached = [];

	public static bool AnyGameInput => s_attached.Any(v => v.HoldsGameInput);

	private bool HoldsGameInput => GameOwnsInput && m_gameInput;

	public bool IsEditorFlying => m_editorFlyActive;
	public static bool AnyEditorFlying => s_attached.Any(v => v.m_editorFlyActive);
	private bool GameOwnsInput => PlayMode && !CanControlEditorCamera; 
	private bool ShouldForward => GameOwnsInput ? m_gameInput : IsFocused;
	private bool ShouldForwardPointer => !GameOwnsInput || m_gameInput || m_overlayCursor;
	private bool MouseLocked => m_captured && !m_editorFlyActive;
	
	/**
	 * @brief Leaving play mode releases held input and the mouse; entering it applies an early mouse lock
	 * @param change Changed property
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property != PlayModeProperty) return;

		if (!change.GetNewValue<bool>()) {
			ReleaseHeldInput();
			m_gameInput = false;
			m_mouseLockRequested = false;
			m_overlayCursor = false;
			UpdateCapture();
		} else if (m_mouseLockRequested) {
			// the game locks the mouse as it starts
			// this is a problem because it can land before PlayMode flips
			if (GameOwnsInput && IsEffectivelyVisible) m_gameInput = true;
			UpdateCapture();
		}
	}

	// sends a release for everything still held so the game never sees an action stuck down
	// this is a bit hackky ngl
	private void ReleaseHeldInput() {
		if (m_engine is null) {
			m_heldButtons.Clear();
			m_heldKeys.Clear();
			return;
		}

		foreach (var button in m_heldButtons)
			Events.Send(new WindowMouseButton { Button = button, Action = ActionReleased, Mods = 0 });
		m_heldButtons.Clear();

		foreach (var key in m_heldKeys)
			Events.Send(new WindowKey { Key = MapKey(key).key, Scancode = MapKey(key).scancode, Actions = ActionReleased, Mods = 0 });
		m_heldKeys.Clear();
	}

	/**
	 * @brief The game locked or unlocked the mouse
	 * @param e Lock event
	 */
	private void OnMouseLock(WindowMouseLock e) {
		// remembered outside play mode too
		m_mouseLockRequested = e.Locked;
		if (!PlayMode) return;
		if (e.Locked && GameOwnsInput && IsEffectivelyVisible) m_gameInput = true;
		UpdateCapture();
	}

	private void UpdateCapture() {
		var capture = m_editorFlyActive || (GameOwnsInput && m_gameInput && m_mouseLockRequested && !m_overlayCursor);
		if (capture == m_captured) return;
		if (capture) BeginCapture();
		else ReleaseCapture();
	}

	private void SyncOverlayCursor() {
		var owned = PlayMode && ToastEngine.DebugOverlayOwnsCursor;
		if (owned == m_overlayCursor) return;
		m_overlayCursor = owned;
		UpdateCapture();
	}

	private void BeginCapture() {
		Focus();
		// hide the cursor over the whole window
		Cursor = new Cursor(StandardCursorType.None);
		if (m_topLevel is not null) m_topLevel.Cursor = Cursor;
		m_captured = true;
		// while captured every pointer event in the app routes here, so the rest of the UI
		// can't steal clicks or focus
		m_pointer?.Capture(Surface);
		ForceHiddenCursor();
		if (m_editorFlyActive) {
			RecenterLockedPointer();
			return;
		}

		m_lockPoint = m_lastPointerPoint;
		// resume from what the engine last saw or delta cursor actions read the gap as a flick
		m_lockVirtual = m_lastSentMouse ?? m_lastPointerPoint * RenderScaling();
		RecenterLockedPointer();
		_ = ShowFocusHintAsync();
	}

	private void RecenterLockedPointer() {
		if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
		var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
		var point = m_editorFlyActive ? m_lastFlyPoint : m_lockPoint;
		if (Math.Abs(point.X - center.X) < Bounds.Width / 4 &&
		    Math.Abs(point.Y - center.Y) < Bounds.Height / 4) return;

		var screen = this.PointToScreen(center);
		if (!WarpPointer(screen.X, screen.Y)) return;
		if (m_editorFlyActive) m_lastFlyPoint = center;
		else m_lockPoint = center;
	}

	/**
	 * @brief Moves the OS cursor
	 * @param x Screen x
	 * @param y Screen y
	 * @return False if unsupported here
	 */
	private static bool WarpPointer(int x, int y) {
		if (OperatingSystem.IsWindows()) return SetCursorPos(x, y);
		if (!OperatingSystem.IsLinux()) return false;
		if (!s_x11DisplayChecked) {
			s_x11DisplayChecked = true;
			try { s_x11Display = XOpenDisplay(IntPtr.Zero); }
			catch (DllNotFoundException) { return false; }
			catch (EntryPointNotFoundException) { return false; }
		}
		if (s_x11Display == IntPtr.Zero) return false;
		XWarpPointer(s_x11Display, IntPtr.Zero, XDefaultRootWindow(s_x11Display), 0, 0, 0, 0, x, y);
		XFlush(s_x11Display);
		return true;
	}

	/**
	 * @brief Win32 SetCursorPos
	 * @param x Screen x
	 * @param y Screen y
	 * @return True on success
	 */
	[LibraryImport("user32.dll", EntryPoint = "SetCursorPos")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static partial bool SetCursorPos(int x, int y);
	/**
	 * @brief Opens the X11 display
	 * @param name Display name, or zero for the default
	 * @return Display, or zero
	 */
	[LibraryImport("libX11.so.6", EntryPoint = "XOpenDisplay")]
	private static partial IntPtr XOpenDisplay(IntPtr name);
	/**
	 * @brief Root window of the display
	 * @param display Display
	 * @return Root window
	 */
	[LibraryImport("libX11.so.6", EntryPoint = "XDefaultRootWindow")]
	private static partial IntPtr XDefaultRootWindow(IntPtr display);
	/**
	 * @brief Moves the X11 pointer
	 * @param display      Display
	 * @param source       Source window, zero for any
	 * @param destination  Window the coordinates are relative to
	 * @param sourceX      Source rectangle x
	 * @param sourceY      Source rectangle y
	 * @param sourceWidth  Source rectangle width
	 * @param sourceHeight Source rectangle height
	 * @param destinationX Target x
	 * @param destinationY Target y
	 * @return X11 status
	 */
	[LibraryImport("libX11.so.6", EntryPoint = "XWarpPointer")]
	private static partial int XWarpPointer(IntPtr display, IntPtr source, IntPtr destination,
		int sourceX, int sourceY, uint sourceWidth, uint sourceHeight, int destinationX, int destinationY);
	/**
	 * @brief Flushes X11 requests
	 * @param display Display
	 * @return X11 status
	 */
	[LibraryImport("libX11.so.6", EntryPoint = "XFlush")]
	private static partial int XFlush(IntPtr display);

	private void ReleaseCapture() {
		m_captured = false;
		if (m_pointer?.Captured == Surface) m_pointer.Capture(null);
		Cursor = Cursor.Default;
		if (m_topLevel is not null) {
			m_topLevel.Cursor = null;
			if (m_topLevel.PlatformImpl is { } impl) s_setCursor?.Invoke(impl, [null]); // back to the arrow right away
		}
	}

	// re-asserts the hidden cursor behind the property system's back; see s_cursorImpl
	private void ForceHiddenCursor() {
		if (!m_captured || m_topLevel?.PlatformImpl is not { } impl || Cursor is not { } cursor) return;
		s_setCursor?.Invoke(impl, [s_cursorImpl?.GetValue(cursor)]);
	}

	// keeps the pointer grabbed during play; called from every pointer event
	/**
	 * @brief Remembers the pointer and re-captures it if captured mode lost it
	 * @param pointer Pointer
	 */
	private void TrackPointer(IPointer pointer) {
		m_pointer = pointer;
		if (m_captured && pointer.Captured != Surface) pointer.Capture(Surface);
	}

	// visible for 2s total: 1s solid, then a 1s opacity fade
	/**
	 * @brief Shows the "Press (backtick) to loose focus" hint for 2 s, then fades it out over 1 s
	 * @return Completes when hidden or canceled
	 */
	private async Task ShowFocusHintAsync() {
		m_hintCts?.Cancel();
		var cts = m_hintCts = new CancellationTokenSource();

		m_hintTransitions ??= [
			new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromSeconds(1) }
		];

		FocusHint.Transitions = null; // appear instantly, only the fade-out animates
		FocusHint.Opacity = 1;
		FocusHint.IsVisible = true;

		try {
			await Task.Delay(2000, cts.Token);
			FocusHint.Transitions = m_hintTransitions;
			FocusHint.Opacity = 0;
			await Task.Delay(1000, cts.Token);
			FocusHint.IsVisible = false;
		} catch (TaskCanceledException) {
			// a newer capture restarted the hint
		}
	}

	/**
	 * @brief Subscribes to mouse lock, hooks window events, creates the trackpad bridge and starts the frame loop
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) {
		editor.Engine.ExtensionEvents.Changed -= OnExtensionsChanged;
		editor.Engine.ExtensionEvents.Changed += OnExtensionsChanged;
		s_attached.Add(this);
		m_engine ??= (DataContext as WorkspaceViewModel)?.Engine;

		m_listener ??= new Listener();
		m_listener.SubscribeOnUiThread<WindowMouseLock>(OnMouseLock);

		// capture auto-clears on every mouse-up and events outside our bounds never reach us
		m_topLevel = TopLevel.GetTopLevel(this);
		m_topLevel?.AddHandler(PointerMovedEvent, OnTopLevelPointerMoved, RoutingStrategies.Tunnel, true);
		if (m_topLevel is Window window) window.Deactivated += OnWindowDeactivated;
		if (OperatingSystem.IsWindows() && TrackpadBridge.Supported &&
		    m_topLevel?.TryGetPlatformHandle() is { } platformHandle &&
		    platformHandle.HandleDescriptor == "HWND")
			m_trackpadHandle = TrackpadBridge.Create(platformHandle.Handle);

		m_frameLoopActive = true;
		ScheduleFrame();
	}

	private void ScheduleFrame() {
		if (!m_frameLoopActive || m_topLevel is null)
			return;

		m_topLevel.RequestAnimationFrame(_ => {
			if (!m_frameLoopActive)
				return;

			OnTick(this, EventArgs.Empty);

			// rearm from the callback so stalled compositing stops frame requests
			ScheduleFrame();
		});
	}

	/**
	 * @brief Ends fly and capture, releases input, stops the frame loop and drops the presenter
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) {
		s_attached.Remove(this);
		if (m_editorFlyActive) EndEditorFly();
		ReleaseFlyKeys();
		ReleaseHeldInput();
		m_gameInput = false;
		UpdateCapture();
		m_listener?.Dispose();
		m_listener = null;

		m_topLevel?.RemoveHandler(PointerMovedEvent, OnTopLevelPointerMoved);
		if (m_topLevel is Window window) window.Deactivated -= OnWindowDeactivated;
		if (m_trackpadHandle != 0) {
			TrackpadBridge.Destroy(m_trackpadHandle);
			m_trackpadHandle = 0;
		}
		m_topLevel = null;

		// stops the callback rearming
		m_frameLoopActive = false;

		m_shared?.Dispose();
		m_shared = null;
		editor.Engine.ExtensionEvents.Changed -= OnExtensionsChanged;
	}

	// a reloaded renderer is a new output target so renegotiate size and textures
	private void OnExtensionsChanged() {
		m_shared?.Dispose();
		m_shared = null;
		// reloaded extensions start from defaults, so send the size and the display scale again
		// (RmlUi drew the HUD at a 1.0 ratio until the next DPI change)
		m_surfaceW = 0;
		m_surfaceH = 0;
		m_lastScale = 0;

		// a reloaded toast-input starts with no trackers: the old handle belonged to the unloaded library
		// (which took its window hook down with it), so ask the new one for a fresh tracker
		if (m_trackpadHandle != 0) {
			TrackpadBridge.Destroy(m_trackpadHandle);
			m_trackpadHandle = 0;
		}
		if (OperatingSystem.IsWindows() && TrackpadBridge.Supported &&
		    m_topLevel?.TryGetPlatformHandle() is { } platformHandle &&
		    platformHandle.HandleDescriptor == "HWND")
			m_trackpadHandle = TrackpadBridge.Create(platformHandle.Handle);
	}

	/**
	 * @brief Alt-tab: ends fly mode and releases held input
	 * @param sender Window
	 * @param e      Unused
	 */
	private void OnWindowDeactivated(object? sender, EventArgs e) {
		// alt-tabbing
		if (m_editorFlyActive) EndEditorFly();
		ReleaseHeldInput();
		ReleaseFlyKeys();
	}

	/**
	 * @brief Window-wide pointer moves keep the capture and hidden cursor
	 * @param sender Window
	 * @param e      Move event
	 */
	private void OnTopLevelPointerMoved(object? sender, PointerEventArgs e) {
		TrackPointer(e.Pointer);
		ForceHiddenCursor();
	}

	/**
	 * @brief Per-frame work: cursor and capture upkeep, trackpad, size, and getting the frame on screen
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnTick(object? sender, EventArgs e) {
		SyncOverlayCursor();

		// re-grab the pointer even while the mouse sits still
		if (m_captured && m_pointer is { } pointer && pointer.Captured != Surface) {
			pointer.Capture(Surface);
			ForceHiddenCursor();
		}

		if (!IsEffectivelyVisible) {
			HideTrackpadViewport();
			m_wasVisible = false;
			return;
		}

		UpdateTrackpadViewport();
		PollTrackpadGestures();

		if (!m_wasVisible) {
			m_wasVisible = true;
			m_surfaceW = 0;
			m_surfaceH = 0;
		}

		s_attached.Add(this);
		m_engine ??= (DataContext as WorkspaceViewModel)?.Engine;
		if (m_engine is null)
			return;

		var hasViewport = ToastEngine.HasViewport;
		NoViewport.IsVisible = ToastEngine.IsEngineReady && !hasViewport;
		if (!hasViewport) {
			// a viewport that shows up later gets the size again
			m_surfaceW = 0;
			m_surfaceH = 0;
			return;
		}

		if (!OwnsEngineFrame) {
			// forget the size so it is resent once this viewport owns the frame
			m_surfaceW = 0;
			m_surfaceH = 0;
			return;
		}

		// GPU sharing first; it reports failure and we fall back to copying pixels below
		SendResizeIfChanged();

		if (m_shared is null && !GraphicsDebuggerDetector.IsAttached && !s_forceViewportReadback) {
			m_shared = new SharedViewportPresenter(
				SurfaceHost, m_engine,
				() => (DataContext as WorkspaceViewModel)?.NotePresentedFrame(),
				() => m_frameLoopActive && IsEffectivelyVisible && OwnsEngineFrame
			);
			m_shared.Start();
		}
		if (m_shared is { Failed: false }) {
			if (!m_shared.Active) return;
			if (Surface.IsVisible) {
				Surface.IsVisible = false;
				Surface.Source = null;
				m_bitmap = null;
			}
			if (m_shared.Tick()) (DataContext as WorkspaceViewModel)?.NotePresentedFrame();
			return;
		}
		Surface.IsVisible = true;

		// pixel copy: peek at the size and frame id, reallocate if needed, copy only new frames
		var peek = m_engine.TryGetViewportFrame(IntPtr.Zero, 0, out var dims);
		if (peek == 0 || dims.width == 0 || dims.height == 0)
			return;
		if (m_bitmap is not null && dims.frame_id == m_lastFrameId)
			return;

		if (m_bitmap is null
		    || m_bitmap.PixelSize.Width != (int)dims.width
		    || m_bitmap.PixelSize.Height != (int)dims.height)
			AllocateBitmap((int)dims.width, (int)dims.height);

		if (m_bitmap is null)
			return;

		int result;
		var changed = false;

		using (var fb = m_bitmap.Lock()) {
			var capacity = (uint)(fb.RowBytes * fb.Size.Height);
			result = m_engine.TryGetViewportFrame(fb.Address, capacity, out var info);
			if (result == 1) {
				changed = info.frame_id != m_lastFrameId;
				m_lastFrameId = info.frame_id;
			}
		}

		if (result == 1 && changed) {
			Surface.InvalidateVisual();
			(DataContext as WorkspaceViewModel)?.NotePresentedFrame();
		}
	}

	private bool CanControlEditorCamera => DataContext is WorkspaceViewModel { GameCamera: false };

	/**
	 * @brief Sends a pan/zoom gesture to the editor camera
	 * @param dx   Horizontal pan
	 * @param dy   Vertical pan
	 * @param zoom Zoom amount
	 */
	private void SendEditorCameraGesture(float dx, float dy, float zoom) {
		if (!CanControlEditorCamera || m_engine is null) return;
		Events.Send(new EditorCameraGesture { Dx = dx, Dy = dy, Zoom = zoom });
	}

	private void PollTrackpadGestures() {
		if (m_trackpadHandle == 0) return;
		TrackpadBridge.Update(m_trackpadHandle);

		if (!CanControlEditorCamera) return;
		if (!TrackpadBridge.Drain(m_trackpadHandle, out var gesture)) return;

		var sign = gesture.Inverted != 0 ? 1f : -1f;
		SendEditorCameraGesture(gesture.PanX * sign, gesture.PanY * sign, gesture.Zoom);
	}

	private void UpdateTrackpadViewport() {
		if (m_trackpadHandle == 0 || m_topLevel is null) return;
		var origin = this.TranslatePoint(default, m_topLevel);
		if (origin is null) return;

		var scale = RenderScaling();
		var x = (int)Math.Round(origin.Value.X * scale);
		var y = (int)Math.Round(origin.Value.Y * scale);
		var width = Math.Max(1, (int)Math.Round(Bounds.Width * scale));
		var height = Math.Max(1, (int)Math.Round(Bounds.Height * scale));
		if (x == m_trackpadX && y == m_trackpadY && width == m_trackpadW && height == m_trackpadH) return;

		m_trackpadX = x;
		m_trackpadY = y;
		m_trackpadW = width;
		m_trackpadH = height;
		TrackpadBridge.SetRect(m_trackpadHandle, x, y, width, height);
	}

	private void HideTrackpadViewport() {
		if (m_trackpadHandle == 0 || m_trackpadX == int.MinValue) return;
		m_trackpadX = int.MinValue;
		TrackpadBridge.SetRect(m_trackpadHandle, -32000, -32000, 1, 1);
	}

	/**
	 * @brief Pinch gesture: zoom
	 * @param sender Unused
	 * @param e      Gesture delta
	 */
	private void OnTouchpadMagnify(object? sender, PointerDeltaEventArgs e) {
		if (!CanControlEditorCamera) return;
		SendEditorCameraGesture(0f, 0f, (float)(e.Delta.X != 0 ? e.Delta.X : e.Delta.Y) * PinchZoomScale);
		e.Handled = true;
	}

	/**
	 * @brief Creates the pixel-copy bitmap
	 * @param width  Pixels
	 * @param height Pixels
	 */
	private void AllocateBitmap(int width, int height) {
		if (width <= 0 || height <= 0)
			return;

		m_bitmap = new WriteableBitmap(
			new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
		Surface.Source = m_bitmap;
		m_lastFrameId = 0;
	}

	/**
	 * @brief Display scale of the window
	 * @return Scale, 1 if unknown
	 */
	private double RenderScaling() {
		return TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
	}

	private void SendResizeIfChanged() {
		if (m_engine is null)
			return;

		var scale = RenderScaling();

		if (Math.Abs(scale - m_lastScale) > 1e-6) {
			m_lastScale = scale;
			Events.Send(new WindowDisplayScale { Scale = (float)scale });
		}

		var width = Math.Max(1, (int)Math.Round(Bounds.Width * scale));
		var height = Math.Max(1, (int)Math.Round(Bounds.Height * scale));

		if (width == m_surfaceW && height == m_surfaceH)
			return;

		m_surfaceW = width;
		m_surfaceH = height;
		Events.Send(new WindowResize {
			Width = width,
			Height = height
		});
	}

	/**
	 * @brief Tracks the pointer
	 * @param e Pointer event
	 */
	protected override void OnPointerEntered(PointerEventArgs e) {
		base.OnPointerEntered(e);
		TrackPointer(e.Pointer);
	}

	/**
	 * @brief Keeps focus while the game has the mouse locked; otherwise releases game input and fly keys
	 * @param sender Unused
	 * @param e      Unused
	 */
	private void OnLostFocus(object? sender, RoutedEventArgs e) {
		if (MouseLocked)
			Dispatcher.UIThread.Post(() => {
				if (MouseLocked) Focus();
			});
		else {
			if (GameOwnsInput) {
				ReleaseHeldInput();
				m_gameInput = false;
			}
			// what SDL sends a standalone game when its window loses focus
			if (m_engine is not null) Events.Send(new WindowFocus { Focused = false });
		}

		if (m_editorFlyActive) EndEditorFly();
		ReleaseFlyKeys();
	}

	/**
	 * @brief Tells the engine the viewport has keyboard focus, like a game window gaining focus
	 * @param sender  Unused
	 * @param e       Unused
	 */
	private void OnGotFocus(object? sender, FocusChangedEventArgs e) {
		if (m_engine is not null) Events.Send(new WindowFocus { Focused = true });
	}

	// RMB released, focus lost, or the control detached mid-drag
	private void EndEditorFly() {
		m_editorFlyActive = false;
		UpdateCapture();
		if (m_engine is not null) Events.Send(new EditorCameraFlyMode { Active = false });

		if (!m_flyUp && !m_flyDown) return;
		m_flyUp = m_flyDown = false;
		SendFlyMoveState();
	}

	private void ReleaseFlyKeys() {
		if (!m_flyForward && !m_flyBack && !m_flyLeft && !m_flyRight && !m_flyUp && !m_flyDown && !m_flyBoost) return;
		m_flyForward = m_flyBack = m_flyLeft = m_flyRight = m_flyUp = m_flyDown = m_flyBoost = false;
		SendFlyMoveState();
	}

	private void SendFlyMoveState() {
		if (m_engine is null) return;
		Events.Send(new EditorCameraMoveState {
			Forward = m_flyForward,
			Back = m_flyBack,
			Left = m_flyLeft,
			Right = m_flyRight,
			Up = m_flyUp,
			Down = m_flyDown,
			Boost = m_flyBoost
		});
	}

	/**
	 * @brief Handles WASD/QE/Shift for the editor camera
	 * @param e       Key event
	 * @param pressed True on key down
	 * @return True if the key moved the camera
	 */
	private bool HandleFlyKey(KeyEventArgs e, bool pressed) {
		if (pressed && !CanMoveEditorCamera(e)) return false;

		bool held;
		switch (e.Key) {
			case Key.W: held = m_flyForward; m_flyForward = pressed; break;
			case Key.S: held = m_flyBack; m_flyBack = pressed; break;
			case Key.A: held = m_flyLeft; m_flyLeft = pressed; break;
			case Key.D: held = m_flyRight; m_flyRight = pressed; break;
			case Key.E when m_editorFlyActive || m_flyUp: held = m_flyUp; m_flyUp = pressed; break;
			case Key.Q when m_editorFlyActive || m_flyDown: held = m_flyDown; m_flyDown = pressed; break;
			case Key.LeftShift or Key.RightShift: held = m_flyBoost; m_flyBoost = pressed; break;
			default: return false;
		}

		if (!pressed && !held) return false;
		SendFlyMoveState();
		return true;
	}

	/**
	 * @brief Camera keys work with the editor camera and no Ctrl/Alt/Meta (unless flying)
	 * @param e Key event
	 * @return True if allowed
	 */
	private bool CanMoveEditorCamera(KeyEventArgs e) {
		if (!CanControlEditorCamera) return false;
		return m_editorFlyActive || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0;
	}

	/**
	 * @brief Fly look, locked-mouse deltas, viewport tools, or a plain mouse position for the engine
	 * @param e Move event
	 */
	protected override void OnPointerMoved(PointerEventArgs e) {
		base.OnPointerMoved(e);
		TrackPointer(e.Pointer);

		var scale = RenderScaling();
		var point = e.GetPosition(this);

		if (m_editorFlyActive) {
			var dx = (float)((point.X - m_lastFlyPoint.X) * scale);
			var dy = (float)((point.Y - m_lastFlyPoint.Y) * scale);
			m_lastFlyPoint = point;
			if (m_engine is not null && (dx != 0f || dy != 0f))
				Events.Send(new EditorCameraLook { Dx = dx, Dy = dy });
			RecenterLockedPointer();
			return;
		}

		if (MouseLocked) {
			var delta = point - m_lockPoint;
			m_lockPoint = point;
			if (delta == default) return; // the recenter warp landing
			m_lockVirtual += delta * scale;
			if (m_engine is not null) {
				m_lastSentMouse = m_lockVirtual;
				Events.Send(new WindowMousePosition { X = (float)m_lockVirtual.X, Y = (float)m_lockVirtual.Y });
			}
			RecenterLockedPointer();
			return;
		}

		m_lastPointerPoint = point;
		if (editor.Extensions.ViewportToolHost.Pointer(editor.Extensions.ViewportPointerKind.Moved, point, Bounds.Size, e)) return;
		if (!ShouldForwardPointer || m_engine is null) return;
		// a gizmo drag follows the cursor past the viewport's edges
		SendMousePosition(point, clamp: !m_gizmoPress);
	}

	/**
	 * @brief Sends the pointer position in pixels
	 * @param point Position in control coordinates
	 * @param clamp Clamp to the viewport; false while a press holds the pointer captured
	 */
	private void SendMousePosition(Point point, bool clamp = true) {
		var scale = RenderScaling();
		var sent = clamp
			? new Point(Math.Clamp(point.X, 0, Bounds.Width) * scale, Math.Clamp(point.Y, 0, Bounds.Height) * scale)
			: new Point(point.X * scale, point.Y * scale);
		m_lastSentMouse = sent;
		Events.Send(new WindowMousePosition { X = (float)sent.X, Y = (float)sent.Y });
	}

	/**
	 * @brief Right button starts fly mode; other presses go to viewport tools, then to the engine
	 * @param e Press event
	 */
	protected override void OnPointerPressed(PointerPressedEventArgs e) {
		base.OnPointerPressed(e);

		var button = ButtonFromUpdateKind(e.GetCurrentPoint(this).Properties.PointerUpdateKind);

		// RMB in edit mode starts the fly camera
		if (CanControlEditorCamera && button == 3) {
			m_editorFlyActive = true;
			m_lastFlyPoint = e.GetPosition(this);
			UpdateCapture();
			TrackPointer(e.Pointer);
			if (m_engine is not null) Events.Send(new EditorCameraFlyMode { Active = true });
			return;
		}

		if (ViewOnly) return;

		if (editor.Extensions.ViewportToolHost.Pointer(editor.Extensions.ViewportPointerKind.Pressed, e.GetPosition(this), Bounds.Size, e)) {
			Focus();
			UpdateCapture();
			TrackPointer(e.Pointer);
			e.Handled = true;
			return;
		}

		if (GameOwnsInput) m_gameInput = true;
		if (!MouseLocked) m_lastPointerPoint = e.GetPosition(this);
		Focus();
		UpdateCapture();

		TrackPointer(e.Pointer);
		if (m_engine is null) return;

		if (ShouldForwardPointer && !MouseLocked) SendMousePosition(e.GetPosition(this));
		// the engine decides whether this press grabbed a gizmo handle; capture every left press
		// with the editor camera so a drag can leave the viewport and still get its release
		if (button == 1 && CanControlEditorCamera && !m_captured && ShouldForwardPointer) {
			m_gizmoPress = true;
			e.Pointer.Capture(Surface);
		}
		if (button != 0) {
			m_heldButtons.Add(button);
			Events.Send(new WindowMouseButton {
				Button = button,
				Action = ActionPressed,
				Mods = SdlMods(e.KeyModifiers)
			});
		}
	}

	/**
	 * @brief Ends fly mode or forwards the release
	 * @param e Release event
	 */
	protected override void OnPointerReleased(PointerReleasedEventArgs e) {
		base.OnPointerReleased(e);
		TrackPointer(e.Pointer);

		var button = ButtonFromUpdateKind(e.GetCurrentPoint(this).Properties.PointerUpdateKind);

		if (m_editorFlyActive && button == 3) {
			EndEditorFly();
			return;
		}

		if (ViewOnly) return;

		if (button == 1 && m_gizmoPress) {
			// cleared first so the capture loss below isn't taken for a lost drag
			m_gizmoPress = false;
			if (!m_captured && e.Pointer.Captured == Surface) e.Pointer.Capture(null);
		}

		if (editor.Extensions.ViewportToolHost.Pointer(editor.Extensions.ViewportPointerKind.Released, e.GetPosition(this), Bounds.Size, e)) {
			RegrabPointerSoon();
			e.Handled = true;
			return;
		}

		var wasHeld = button != 0 && m_heldButtons.Remove(button);
		RegrabPointerSoon();
		if ((!wasHeld && !ShouldForward) || m_engine is null) return;

		if (button != 0)
			Events.Send(new WindowMouseButton {
				Button = button,
				Action = ActionReleased,
				Mods = SdlMods(e.KeyModifiers)
			});
	}

	/**
	 * @brief Ends a gizmo press whose capture was taken away (focus stolen, another capture) without a release
	 * @param sender Surface
	 * @param e      Capture lost event
	 */
	private void OnSurfaceCaptureLost(object? sender, PointerCaptureLostEventArgs e) {
		if (!m_gizmoPress) return;
		var pointer = e.Pointer;
		// looked at once the capture change settles: a capture that moved to another part of this
		// control (the press's own implicit capture) is taken back, anything else ends the press
		Dispatcher.UIThread.Post(() => {
			if (!m_gizmoPress || pointer.Captured == Surface) return;
			if (pointer.Captured is Visual visual && (visual == this || this.IsVisualAncestorOf(visual))) {
				pointer.Capture(Surface);
				return;
			}
			m_gizmoPress = false;
			if (!m_heldButtons.Remove(1) || m_engine is null) return;
			Events.Send(new WindowMouseButton { Button = 1, Action = ActionReleased, Mods = 0 });
		}, DispatcherPriority.Input);
	}

	/**
	 * @brief Forwards Shift and Ctrl during a gizmo press, even where the fly camera or the editor's shortcuts take them
	 * @param e      Key event
	 * @param action ActionPressed or ActionReleased
	 */
	private void SendGizmoModifier(KeyEventArgs e, int action) {
		if (!m_gizmoPress) return;
		if (e.Key is not (Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl)) return;
		SendKey(e, action);
	}

	// avalonia drops pointer capture after every mouse up
	private void RegrabPointerSoon() {
		if (!m_captured) return;
		Dispatcher.UIThread.Post(() => {
			if (m_captured && m_pointer is { } pointer && pointer.Captured != Surface) pointer.Capture(Surface);
		}, DispatcherPriority.Input);
	}

	/**
	 * @brief Wheel: viewport tools, trackpad pan/zoom, orbit zoom, fly speed, or forwarded to the engine, in that order
	 * @param e Wheel event
	 */
	protected override void OnPointerWheelChanged(PointerWheelEventArgs e) {
		base.OnPointerWheelChanged(e);

		if (editor.Extensions.ViewportToolHost.Pointer(editor.Extensions.ViewportPointerKind.Wheel, e.GetPosition(this), Bounds.Size, e, e.Delta.Y)) {
			e.Handled = true;
			return;
		}

		if (m_trackpadHandle != 0) {
			if (TrackpadBridge.Active(m_trackpadHandle)) {
				e.Handled = true;
				return;
			}
		} else if (CanControlEditorCamera && e.KeyModifiers.HasFlag(KeyModifiers.Control)) {
			SendEditorCameraGesture(0f, 0f, (float)e.Delta.Y * PinchZoomScale);
			e.Handled = true;
			return;
		} else if (CanControlEditorCamera && (e.Delta.X != 0 || Math.Abs(e.Delta.Y % 1.0) > TrackpadNotchEpsilon)) {
			SendEditorCameraGesture((float)(e.Delta.X * PanScale), (float)(e.Delta.Y * PanScale), 0f);
			e.Handled = true;
			return;
		}

		// orbit always zooms; orthographic free mode zooms too, unless the fly camera is active (then the wheel is fly speed)
		if (CanControlEditorCamera && DataContext is WorkspaceViewModel wheelVm &&
		    (wheelVm.CameraMode == CameraMode.Orbit ||
		     (wheelVm.Projection == CameraProjection.Orthographic && !m_editorFlyActive))) {
			SendEditorCameraGesture(0f, 0f, (float)e.Delta.Y * WheelZoomScale);
			e.Handled = true;
			return;
		}

		// scrolling while flying adjusts fly speed
		if (m_editorFlyActive) {
			if (DataContext is WorkspaceViewModel vm) vm.StepCameraSpeedFromWheel(e.Delta.Y);
			e.Handled = true;
			return;
		}

		if ((!ShouldForward && !m_overlayCursor) || m_engine is null) return;

		Events.Send(new WindowMouseScroll {
			X = (float)e.Delta.X,
			Y = (float)e.Delta.Y
		});
	}

	/**
	 * @brief Ctrl/Cmd combos belong to the editor unless the game holds input
	 * @param e Key event
	 * @return True if the editor should handle it
	 */
	private bool IsEditorShortcut(KeyEventArgs e) {
		return !HoldsGameInput && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta));
	}

	/**
	 * @brief Key routing: viewport tools, F12 capture, console text, backtick release, camera keys, Ctrl+V paste, then the engine
	 * @param e Key event
	 */
	protected override void OnKeyDown(KeyEventArgs e) {
		base.OnKeyDown(e);

		if (editor.Extensions.ViewportToolHost.Key(e)) {
			e.Handled = true;
			return;
		}

		// F12 is a GPU frame capture when RenderDoc or Nsight Graphics is in the process, and the in-game
		// console otherwise. Doing both made every console toggle ask for a capture and log a warning
		if (e.Key == Key.F12) {
			if (GraphicsDebuggerDetector.IsAttached) {
				if (m_engine is not null) Events.Send(new CaptureFrame());
			} else {
				SendKey(e, ActionPressed);
			}
			e.Handled = true;
			return;
		}

		if (ToastEngine.ConsoleOpen) {
			// the paste below the console branch was never reached while the console had the keyboard
			if (e.Key == Key.V && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))) {
				e.Handled = true;
				_ = PasteClipboardAsync();
				return;
			}

			var sent = SendKey(e, ActionPressed);

			m_consoleTextSent = false;
			if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt) &&
			    !string.IsNullOrEmpty(e.KeySymbol) && !char.IsControl(e.KeySymbol[0])) {
				foreach (var rune in e.KeySymbol.AsSpan().EnumerateRunes()) Events.Send(new WindowChar { Key = (uint)rune.Value });
				m_consoleTextSent = true;
			}

			if (sent || m_consoleTextSent) e.Handled = true;
			return;
		}

		// backtick frees the mouse during play; never forwarded to the game
		if (PlayMode && e.Key == Key.OemTilde) {
			ReleaseHeldInput();
			m_gameInput = false;
			UpdateCapture();
			e.Handled = true;
			return;
		}

		// before the fly keys, which keep Shift for boost, and the Ctrl shortcut check below
		SendGizmoModifier(e, ActionPressed);

		if (HandleFlyKey(e, true)) {
			e.Handled = true;
			return;
		}

		if (PlayMode && ShouldForward && e.Key == Key.V &&
		    (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))) {
			e.Handled = true;
			_ = PasteClipboardAsync();
			return;
		}

		if (IsEditorShortcut(e)) return;
		if (SendKey(e, ActionPressed)) e.Handled = true;
	}

	/**
	 * @brief Key release routing, mirroring OnKeyDown
	 * @param e Key event
	 */
	protected override void OnKeyUp(KeyEventArgs e) {
		base.OnKeyUp(e);

		if (e.Key == Key.F12) {
			if (!GraphicsDebuggerDetector.IsAttached) SendKey(e, ActionReleased);
			e.Handled = true;
			return;
		}

		if (ToastEngine.ConsoleOpen) {
			if (SendKey(e, ActionReleased)) e.Handled = true;
			return;
		}

		SendGizmoModifier(e, ActionReleased);

		if (HandleFlyKey(e, false)) {
			e.Handled = true;
			return;
		}

		if (IsEditorShortcut(e)) return;
		if (SendKey(e, ActionReleased)) e.Handled = true;
	}

	// PlayModeShortcuts marks Alt handled at the window during play so the normal key overrides never see it
	/**
	 * @brief Still forwards Alt to the game when PlayModeShortcuts already handled it at the window
	 * @param sender Unused
	 * @param e      Key event
	 */
	private void OnSwallowedAlt(object? sender, KeyEventArgs e) {
		if (!PlayModeShortcuts.Blocked || !PlayModeShortcuts.IsAlt(e.Key)) return;
		SendKey(e, e.RoutedEvent == KeyDownEvent ? ActionPressed : ActionReleased);
	}

	// F4 still reaches the engine after the backtick freed the mouse
	/**
	 * @brief Keys that reach the engine even without game input (F12, F4 in play, anything with the console open)
	 * @param key Key
	 * @return True if always forwarded
	 */
	private bool IsOverlayKey(Key key) => key == Key.F12 || (PlayMode && key == Key.F4) || ToastEngine.ConsoleOpen;

	/**
	 * @brief Sends a WindowKey event if this viewport should forward it
	 * @param e      Key event
	 * @param action ActionPressed or ActionReleased
	 * @return True if sent
	 */
	private bool SendKey(KeyEventArgs e, int action) {
		var wasHeld = action == ActionReleased && m_heldKeys.Remove(e.Key);
		if ((!wasHeld && !ShouldForward && !IsOverlayKey(e.Key)) || m_engine is null) return false;
		if (action == ActionPressed) m_heldKeys.Add(e.Key);

		var (key, scancode) = MapKey(e.Key);
		Events.Send(new WindowKey {
			Key = key,
			Scancode = scancode,
			Actions = action,
			Mods = SdlMods(e.KeyModifiers)
		});
		return true;
	}

	private bool m_consoleTextSent;

	/**
	 * @brief Forwards typed characters as WindowChar
	 * @param e Text event
	 */
	protected override void OnTextInput(TextInputEventArgs e) {
		base.OnTextInput(e);
		if (m_consoleTextSent) {
			m_consoleTextSent = false;
			return;
		}
		if ((!ShouldForward && !ToastEngine.ConsoleOpen) || m_engine is null || string.IsNullOrEmpty(e.Text)) return;

		foreach (var rune in e.Text.AsSpan().EnumerateRunes()) Events.Send(new WindowChar { Key = (uint)rune.Value });
	}

	/**
	 * @brief Ctrl+V in play: types the clipboard text into the game
	 * @return Completes after sending
	 */
	private async Task PasteClipboardAsync() {
		if ((!ShouldForward && !ToastEngine.ConsoleOpen) || m_engine is null) return;
		var clipboard = m_topLevel?.Clipboard;
		if (clipboard is null) return;
		var data = await clipboard.TryGetDataAsync();
		if (data is null) return;

		foreach (var item in data.Items) {
			if (!item.Formats.Contains(DataFormat.Text)) continue;
			if (await item.TryGetRawAsync(DataFormat.Text) is not string text || string.IsNullOrEmpty(text)) continue;

			foreach (var rune in text.EnumerateRunes())
				Events.Send(new WindowChar { Key = (uint)rune.Value });
			return;
		}
	}

	/**
	 * @brief SDL button number: 1 left, 2 middle, 3 right, 0 other
	 * @param kind Avalonia update kind
	 * @return Button
	 */
	private static int ButtonFromUpdateKind(PointerUpdateKind kind) {
		return kind switch {
			PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => 1,
			PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => 2,
			PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => 3,
			_ => 0
		};
	}

	/**
	 * @brief Converts modifiers to SDL's KMOD bits
	 * @param mods Avalonia modifiers
	 * @return SDL modifier mask
	 */
	private static int SdlMods(KeyModifiers mods) {
		var result = 0;
		if (mods.HasFlag(KeyModifiers.Shift)) result |= 0x0001;
		if (mods.HasFlag(KeyModifiers.Control)) result |= 0x0040;
		if (mods.HasFlag(KeyModifiers.Alt)) result |= 0x0100;
		if (mods.HasFlag(KeyModifiers.Meta)) result |= 0x0400;
		return result;
	}

	// MapKey returns a tuple, which doxygen's C# parser can't match to its docs, so it's kept out. It maps an
	// Avalonia key to an SDL keycode and scancode: letters, digits, arrows, modifiers, F1-F12 and a few
	// editing keys. Anything else maps to (0, 0), which the engine ignores.
	private static (int key, int scancode) MapKey(Key k) {
		if (k is >= Key.A and <= Key.Z) {
			var offset = k - Key.A;
			return ('a' + offset, 4 + offset);
		}

		if (k is >= Key.D0 and <= Key.D9) {
			var digit = k - Key.D0;
			var scancode = digit == 0 ? 39 : 29 + digit;
			return ('0' + digit, scancode);
		}

		return k switch {
			Key.Space => (32, 44),
			Key.Enter => (13, 40),
			Key.Escape => (27, 41),
			Key.Back => (8, 42),
			Key.Tab => (9, 43),
			Key.Right => (ScancodeMask | 79, 79),
			Key.Left => (ScancodeMask | 80, 80),
			Key.Down => (ScancodeMask | 81, 81),
			Key.Up => (ScancodeMask | 82, 82),
			Key.Delete => (127, 76),
			Key.LeftShift => (ScancodeMask | 225, 225),
			Key.RightShift => (ScancodeMask | 229, 229),
			Key.LeftCtrl => (ScancodeMask | 224, 224),
			Key.RightCtrl => (ScancodeMask | 228, 228),
			Key.LeftAlt => (ScancodeMask | 226, 226),
			Key.RightAlt => (ScancodeMask | 230, 230),
			Key.F1 => (ScancodeMask | 58, 58),
			Key.F2 => (ScancodeMask | 59, 59),
			Key.F3 => (ScancodeMask | 60, 60),
			Key.F4 => (ScancodeMask | 61, 61),
			Key.F5 => (ScancodeMask | 62, 62),
			Key.F6 => (ScancodeMask | 63, 63),
			Key.F7 => (ScancodeMask | 64, 64),
			Key.F8 => (ScancodeMask | 65, 65),
			Key.F9 => (ScancodeMask | 66, 66),
			Key.F10 => (ScancodeMask | 67, 67),
			Key.F11 => (ScancodeMask | 68, 68),
			Key.F12 => (ScancodeMask | 69, 69),
			Key.Home => (ScancodeMask | 74, 74),
			Key.End => (ScancodeMask | 77, 77),
			Key.PageUp => (ScancodeMask | 75, 75),
			Key.PageDown => (ScancodeMask | 78, 78),
			_ => (0, 0)
		};
	}
}
