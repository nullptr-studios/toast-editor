/**
 * @file TrackpadBridge.cs
 * @author Xein
 * @date 16 Sep 2026
 * @brief Precision touchpad gestures for the viewport, provided by the toast-input extension
 * @ingroup editor_engine
 */

using System;
using System.Runtime.InteropServices;

namespace editor.Engine;

/**
 * @brief Gesture totals since the last drain; matches the C struct in toast-input
 * @ingroup editor_engine
 */
[StructLayout(LayoutKind.Sequential)]
public struct NativeTrackpadState {
	public float PanX;
	public float PanY;
	public float Zoom;
	public int Inverted;
}

/**
 * @brief Thin wrappers over toast-input's `toast_trackpad_*` exports
 *
 * Every call is a no-op (false or 0) when toast-input isn't loaded, so the
 * viewport just falls back to mouse wheel input.
 *
 * @ingroup editor_engine
 */
internal static class TrackpadBridge {
	internal static bool Supported => (Ext.Get<Ext.IntVoid>(Ext.Input, "toast_trackpad_supported")?.Invoke() ?? 0) != 0;

	/**
	 * @brief Starts tracking gestures over a native window
	 * @param nativeWindow  Platform window handle
	 * @return Tracker handle, 0 when unavailable
	 */
	internal static ulong Create(IntPtr nativeWindow) => Ext.Get<Ext.TrackpadCreate>(Ext.Input, "toast_trackpad_create")?.Invoke(nativeWindow) ?? 0;

	/**
	 * @brief Stops tracking
	 * @param handle  Tracker
	 */
	internal static void Destroy(ulong handle) => Ext.Get<Ext.TrackpadHandle>(Ext.Input, "toast_trackpad_destroy")?.Invoke(handle);

	/**
	 * @brief Limits gestures to the viewport rectangle, in window pixels
	 * @param handle  Tracker
	 * @param x       Left
	 * @param y       Top
	 * @param width   Width
	 * @param height  Height
	 */
	internal static void SetRect(ulong handle, int x, int y, int width, int height) =>
		Ext.Get<Ext.TrackpadRect>(Ext.Input, "toast_trackpad_set_rect")?.Invoke(handle, x, y, width, height);

	/**
	 * @brief Pumps pending gesture input
	 * @param handle  Tracker
	 */
	internal static void Update(ulong handle) => Ext.Get<Ext.TrackpadHandle>(Ext.Input, "toast_trackpad_update")?.Invoke(handle);

	/**
	 * @brief Takes the accumulated gesture and resets it
	 * @param handle  Tracker
	 * @param state   Totals since the last drain
	 * @return True when there was input
	 */
	internal static bool Drain(ulong handle, out NativeTrackpadState state) {
		state = default;
		var fn = Ext.Get<Ext.TrackpadDrain>(Ext.Input, "toast_trackpad_drain");
		return fn is not null && fn(handle, out state) != 0;
	}

	/**
	 * @brief True while fingers are down on the pad
	 * @param handle  Tracker
	 * @return Gesture in progress
	 */
	internal static bool Active(ulong handle) => (Ext.Get<Ext.TrackpadQuery>(Ext.Input, "toast_trackpad_active")?.Invoke(handle) ?? 0) != 0;
}
