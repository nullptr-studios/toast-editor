/**
 * @file ExtensionFfi.cs
 * @author Xein
 * @date 08 Dec 2026
 * @brief Calls into C exports of loaded extension DLLs (the editor's native half, toast-input) by name
 * @ingroup editor_engine
 */

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using editor.Extensions;
using Tomlyn;
using Tomlyn.Model;

namespace editor.Engine;

/**
 * @brief Looks up `extern "C"` functions in extension modules the engine already loaded
 *
 * The engine DLL itself is bound with `[LibraryImport("toast_engine")]` (see
 * ToastEngine). Extensions are different: the engine loads and reloads them
 * at runtime, so we can't bind them statically. Get() finds the module by
 * its library name (extension id with `.` and `-` turned into `_`, e.g.
 * `com.toast.input` becomes `com_toast_input.dll`), resolves the export and
 * caches the delegate keyed by module handle, so a hot reload that loads a
 * new module invalidates the cache entry on its own.
 *
 * Everything the editor's viewport needs (frame readback, shared GPU frames,
 * resize, window state) lives in the editor's own native extension, whose id
 * is read from the `editor.toast` manifest found above the app folder. When
 * that manifest or the export is missing, these wrappers return 0, false or
 * do nothing; they never throw.
 *
 * @code
 * [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
 * delegate int MyQuery(int value);
 * var fn = Ext.Get<MyQuery>("com.me.myext", "myext_query");
 * var result = fn?.Invoke(3) ?? 0;
 * @endcode
 *
 * Extensions should prefer IEditorHost.Export(), which does the same lookup
 * with their own id as the default.
 *
 * @ingroup editor_engine
 * @see @ref arch_ffi
 */
public static class Ext {
	public const string Input = "com.toast.input";
	public static string? EditorFolder { get; } = FindEditorFolder();
	public static string Editor { get; } = ReadEditorId();

	/**
	 * @brief Walks up from AppContext.BaseDirectory to the first folder with an `editor.toast`
	 * @return That folder, or null
	 */
	private static string? FindEditorFolder() {
		for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
			if (File.Exists(Path.Combine(dir.FullName, "editor.toast"))) return dir.FullName;
		return null;
	}

	/**
	 * @brief Reads `id` from `editor.toast`; logs a warning and returns "" on any problem, so callers find no module
	 * instead of crashing
	 * @return The id
	 */
	private static string ReadEditorId() {
		if (EditorFolder is null) {
			Log.Warn($"no editor.toast above {AppContext.BaseDirectory}, the editor extension is not available");
			return "";
		}
		var file = Path.Combine(EditorFolder, "editor.toast");
		try {
			var root = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(file));
			if (root?.TryGetValue("id", out var id) == true && id is string { Length: > 0 } value) return value;
			Log.Warn($"{file} has no id, the editor extension is not available");
		} catch (Exception e) {
			Log.Warn($"{file} could not be read: {e.Message}");
		}
		return "";
	}

	/**
	 * @brief Cached delegate and the module handle it came from
	 * @param Module    Module handle at lookup time
	 * @param Function  Delegate bound to the export
	 * @return The cache entry
	 */
	private sealed record Cached(IntPtr Module, Delegate Function);

	private static readonly ConcurrentDictionary<(string, string, Type), Cached> s_cache = new();

	/**
	 * @brief Win32 lookup of an already loaded module; never loads one
	 * @param name  DLL file name
	 * @return Handle or zero
	 */
	[DllImport("kernel32", CharSet = CharSet.Unicode)]
	private static extern IntPtr GetModuleHandleW(string name);

	/**
	 * @brief Handle of the extension's loaded module
	 *
	 * On Windows this only finds a module the engine already loaded. On Linux
	 * `NativeLibrary.TryLoad` would load it if it isn't, which bumps its
	 * reference count; that's a difference nobody has hit yet but worth knowing.
	 *
	 * @param id  Extension id
	 * @return Module handle, or zero when it isn't loaded
	 */
	private static IntPtr Module(string id) {
		var name = NativeExports.LibraryName(id);
		return OperatingSystem.IsWindows() ? GetModuleHandleW(name + ".dll") : NativeLibrary.TryLoad("lib" + name + ".so", out var handle) ? handle : IntPtr.Zero;
	}

	/**
	 * @brief Returns a delegate for @p function exported by @p extension
	 * @tparam T          Delegate type with `[UnmanagedFunctionPointer(CallingConvention.Cdecl)]`
	 * @param extension   Extension id, e.g. #Editor or #Input
	 * @param function    Export name
	 * @return The delegate, or null when the module isn't loaded or doesn't export the name
	 * @threadsafe
	 */
	public static T? Get<T>(string extension, string function) where T : Delegate {
		var module = Module(extension);
		if (module == IntPtr.Zero) return null;
		var key = (extension, function, typeof(T));
		if (s_cache.TryGetValue(key, out var cached) && cached.Module == module) return (T)cached.Function;
		if (!NativeLibrary.TryGetExport(module, function, out var address)) return null;
		var fn = Marshal.GetDelegateForFunctionPointer<T>(address);
		s_cache[key] = new Cached(module, fn);
		return fn;
	}

	/**
	 * @brief True when @p extension is loaded and exports @p function
	 * @param extension  Extension id
	 * @param function   Export name
	 * @return Availability
	 */
	public static bool Has(string extension, string function) => Module(extension) != IntPtr.Zero && NativeLibrary.TryGetExport(Module(extension), function, out _);

	/**
	 * @brief `toast_viewport_get_frame`
	 * @param dst       Destination buffer
	 * @param capacity  Its size in bytes
	 * @param frame     Filled with size and id
	 * @return 1 copied, 0 no frame, -1 buffer too small
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int ViewportGetFrame(IntPtr dst, uint capacity, out ToastViewportFrame frame);
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void Void();

	/**
	 * @brief `void f(int)`
	 * @param value  Argument
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void VoidInt(int value);

	/**
	 * @brief `void f(int, int)`
	 * @param a  First argument
	 * @param b  Second argument
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void VoidIntInt(int a, int b);

	/**
	 * @brief `int f()`
	 * @return Native result
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int IntVoid();

	/**
	 * @brief `uint32_t f()`
	 * @return Native result
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate uint UIntVoid();

	/**
	 * @brief `toast_viewport_enable_shared`
	 * @param luid  DXGI adapter LUID
	 * @param uuid  16-byte Vulkan device UUID, or null
	 * @return 1 on success
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int EnableShared(ulong luid, byte[]? uuid);

	/**
	 * @brief `toast_viewport_get_shared_frame`
	 * @param frame  Latest shared frame
	 * @return 1 frame, 0 none yet
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int GetSharedFrame(out ToastViewportSharedFrame frame);

	/**
	 * @brief `toast_viewport_export_shared_slot`
	 * @param generation  Swap generation
	 * @param slot        Slot index
	 * @param handles     OS handles of the slot
	 * @return 1 on success
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int ExportSlot(ulong generation, uint slot, out ToastViewportSharedHandles handles);

	/**
	 * @brief `toast_viewport_hold_shared_slot`
	 * @param generation  Swap generation
	 * @param slot        Slot index
	 * @param frameId     Frame being shown
	 * @return 1 when held
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int HoldSlot(ulong generation, uint slot, ulong frameId);

	/**
	 * @brief `toast_viewport_release_shared_slot`
	 * @param generation  Swap generation
	 * @param slot        Slot index
	 * @param consumed    1 if the frame was shown
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void ReleaseSlot(ulong generation, uint slot, int consumed);

	/**
	 * @brief `toast_viewport_resize`
	 * @param width   Pixels
	 * @param height  Pixels
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void Resize(uint width, uint height);

	/**
	 * @brief Copies the latest CPU-readback viewport frame into @p dst
	 * @param dst       Destination, at least `row_pitch * height` bytes
	 * @param capacity  Size of @p dst
	 * @param frame     Size, row pitch and id of the copied frame
	 * @return 1 copied, 0 no frame (or no editor extension), -1 @p dst too small
	 */
	public static int ViewportFrame(IntPtr dst, uint capacity, out ToastViewportFrame frame) {
		frame = default;
		var fn = Get<ViewportGetFrame>(Editor, "toast_viewport_get_frame");
		if (fn is null) return 0;
		return fn(dst, capacity, out frame);
	}

	public static void ViewportReadback() => Get<Void>(Editor, "toast_viewport_request_readback")?.Invoke();

	/**
	 * @brief Resizes the viewport render target
	 * @param w  Width in pixels
	 * @param h  Height in pixels
	 */
	public static void ViewportResize(uint w, uint h) => Get<Resize>(Editor, "toast_viewport_resize")?.Invoke(w, h);

	/**
	 * @brief Switches the renderer to GPU-shared frames
	 * @param luid  Adapter LUID of the compositor
	 * @param uuid  Device UUID or null
	 * @return 1 on success, 0 otherwise
	 */
	public static int ViewportEnableShared(ulong luid, byte[]? uuid) => Get<EnableShared>(Editor, "toast_viewport_enable_shared")?.Invoke(luid, uuid) ?? 0;
	public static void ViewportDisableShared() => Get<Void>(Editor, "toast_viewport_disable_shared")?.Invoke();

	/**
	 * @brief Latest shared frame
	 * @param frame  Filled on success
	 * @return 1 frame, 0 none
	 */
	public static int ViewportSharedFrame(out ToastViewportSharedFrame frame) {
		frame = default;
		var fn = Get<GetSharedFrame>(Editor, "toast_viewport_get_shared_frame");
		return fn is null ? 0 : fn(out frame);
	}

	/**
	 * @brief Exports the OS handles of one shared slot
	 * @param generation  Swap generation
	 * @param slot        Slot index
	 * @param handles     Image and semaphore handles
	 * @return 1 on success
	 */
	public static int ViewportExportSlot(ulong generation, uint slot, out ToastViewportSharedHandles handles) {
		handles = default;
		var fn = Get<ExportSlot>(Editor, "toast_viewport_export_shared_slot");
		return fn is null ? 0 : fn(generation, slot, out handles);
	}

	/**
	 * @brief Keeps the renderer off a slot while the compositor shows it
	 * @param generation  Swap generation
	 * @param slot        Slot index
	 * @param frameId     Frame id
	 * @return 1 when held
	 */
	public static int ViewportHoldSlot(ulong generation, uint slot, ulong frameId) => Get<HoldSlot>(Editor, "toast_viewport_hold_shared_slot")?.Invoke(generation, slot, frameId) ?? 0;

	/**
	 * @brief Gives a held slot back
	 * @param generation  Swap generation
	 * @param slot        Slot index
	 * @param consumed    1 if the frame was shown
	 */
	public static void ViewportReleaseSlot(ulong generation, uint slot, int consumed) => Get<ReleaseSlot>(Editor, "toast_viewport_release_shared_slot")?.Invoke(generation, slot, consumed);

	public static bool HasViewport => (Get<IntVoid>(Editor, "toast_viewport_available")?.Invoke() ?? 0) != 0;

	/**
	 * @brief Tells the renderer about the main window
	 * @param focused    Window has focus
	 * @param minimized  Window is minimized
	 */
	public static void SetWindowState(bool focused, bool minimized) =>
		Get<VoidIntInt>(Editor, "toast_viewport_set_window_state")?.Invoke(focused ? 1 : 0, minimized ? 1 : 0);

	/**
	 * @brief `toast_trackpad_create`
	 * @param window  Native window handle (HWND / NSView)
	 * @return Tracker handle, 0 on failure
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate ulong TrackpadCreate(IntPtr window);

	/**
	 * @brief Trackpad call taking just a handle
	 * @param handle  Tracker handle
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void TrackpadHandle(ulong handle);

	/**
	 * @brief `toast_trackpad_set_rect`
	 * @param handle  Tracker
	 * @param x       Left
	 * @param y       Top
	 * @param w       Width
	 * @param h       Height
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void TrackpadRect(ulong handle, int x, int y, int w, int h);

	/**
	 * @brief `toast_trackpad_drain`
	 * @param handle  Tracker
	 * @param state   Accumulated gesture
	 * @return Non-zero when there was input
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int TrackpadDrain(ulong handle, out NativeTrackpadState state);

	/**
	 * @brief Trackpad yes/no query
	 * @param handle  Tracker
	 * @return Non-zero for yes
	 */
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int TrackpadQuery(ulong handle);
}
