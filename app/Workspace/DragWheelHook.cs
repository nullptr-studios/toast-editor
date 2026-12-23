/**
 * @file DragWheelHook.cs
 * @author Xein
 * @date 20 Nov 2026
 * @brief Windows low-level mouse hook that reads the wheel during a drag-and-drop
 * @ingroup editor_workspace
 */

using System;
using System.Runtime.InteropServices;

namespace editor.Workspace;

/**
 * @brief Lets the hierarchy scroll with the mouse wheel while you drag a node
 *
 * Windows runs drag-and-drop in a modal loop (DoDragDrop), and Avalonia gets no wheel events during it.
 * A `WH_MOUSE_LL` hook still sees them, so HierarchyView installs one for the length of a drag. Windows
 * only: Start() returns null elsewhere, and the wheel just doesn't scroll during drags there.
 * @ingroup editor_workspace
 */
internal sealed class DragWheelHook : IDisposable {
	private const int WhMouseLl = 14;
	private const int WmMouseWheel = 0x020A;
	private const int MouseDataOffset = 8; // MSLLHOOKSTRUCT

	private readonly Action<int> m_onWheel;
	private readonly HookProc m_proc;
	private IntPtr m_hook;

	/**
	 * @brief Stores the callback; Start() installs the hook
	 * @param onWheel Wheel handler
	 */
	private DragWheelHook(Action<int> onWheel) {
		m_onWheel = onWheel;
		m_proc = Callback;
	}

	public void Dispose() {
		if (m_hook == IntPtr.Zero) return;
		UnhookWindowsHookEx(m_hook);
		m_hook = IntPtr.Zero;
	}

	/**
	 * @brief Installs the hook
	 * @param onWheel Called on the UI thread with whole notches (delta / 120)
	 * @return The hook, or null off Windows or if installing failed
	 */
	public static DragWheelHook? Start(Action<int> onWheel) {
		if (!OperatingSystem.IsWindows()) return null;
		var hook = new DragWheelHook(onWheel);
		hook.m_hook = SetWindowsHookEx(WhMouseLl, hook.m_proc, IntPtr.Zero, 0);
		return hook.m_hook == IntPtr.Zero ? null : hook;
	}

	/**
	 * @brief Hook procedure: reports wheel messages and always passes them on
	 * @param code   Hook code; negative means pass straight through
	 * @param wParam Mouse message id
	 * @param lParam Pointer to `MSLLHOOKSTRUCT`
	 * @return CallNextHookEx's result, so other hooks and the app still get the event
	 */
	private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam) {
		if (code >= 0 && wParam.ToInt32() == WmMouseWheel) {
			var data = Marshal.ReadInt32(lParam, MouseDataOffset);
			m_onWheel((short)(data >> 16) / 120);
		}

		return CallNextHookEx(m_hook, code, wParam, lParam);
	}

	/**
	 * @brief Signature of a Win32 `LowLevelMouseProc`
	 * @param code   Hook code
	 * @param wParam Message id
	 * @param lParam Message data
	 * @return Next hook's result
	 */
	private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

	/**
	 * @brief Win32 `SetWindowsHookExW`
	 * @param idHook   Hook type
	 * @param proc     Callback
	 * @param module   Module handle; zero is fine for low-level hooks
	 * @param threadId 0 for all threads
	 * @return Hook handle, or zero on failure
	 */
	[DllImport("user32.dll", SetLastError = true)]
	private static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr module, uint threadId);

	/**
	 * @brief Win32 `UnhookWindowsHookEx`
	 * @param hook Hook handle
	 * @return True on success
	 */
	[DllImport("user32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool UnhookWindowsHookEx(IntPtr hook);

	/**
	 * @brief Win32 `CallNextHookEx`
	 * @param hook   Current hook (ignored by modern Windows)
	 * @param code   Hook code
	 * @param wParam Message id
	 * @param lParam Message data
	 * @return Next hook's result
	 */
	[DllImport("user32.dll")]
	private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
}
