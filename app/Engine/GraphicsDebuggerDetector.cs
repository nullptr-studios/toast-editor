/**
 * @file GraphicsDebuggerDetector.cs
 * @author Xein
 * @date 27 Sep 2026
 * @brief Detects RenderDoc or Nsight injected into the editor process
 * @ingroup editor_engine
 */

using System;
using System.Diagnostics;

namespace editor.Engine;

/**
 * @brief Tells Program to use software rendering for Avalonia when a GPU capture tool is attached
 *
 * Without this, RenderDoc and Nsight hook Avalonia's own D3D/GL swap chain and
 * the captures fill up with UI frames instead of the engine's Vulkan frames.
 *
 * @ingroup editor_engine
 */
public static class GraphicsDebuggerDetector {
	public static readonly bool IsAttached = Detect();

	/**
	 * @brief Scans the loaded modules of this process, any error counts as "not attached"
	 * @return True when a capture module is loaded
	 */
	private static bool Detect() {
		try {
			foreach (ProcessModule module in Process.GetCurrentProcess().Modules) {
				if (IsDebuggerModule(module.ModuleName)) return true;
			}
		} catch {
		}

		return false;
	}

	/**
	 * @brief Matches RenderDoc (any module with "renderdoc" in it) and the Nsight Graphics injection DLLs
	 * @param moduleName  Module file name
	 * @return Match
	 */
	private static bool IsDebuggerModule(string moduleName) {
		if (moduleName.Contains("renderdoc", StringComparison.OrdinalIgnoreCase)) return true;
		return moduleName.Equals("ngfx-capture-injection.dll", StringComparison.OrdinalIgnoreCase) ||
		       moduleName.Equals("Nomad.Injection.dll", StringComparison.OrdinalIgnoreCase) ||
		       moduleName.Equals("Nomad.Injection.Helper.dll", StringComparison.OrdinalIgnoreCase) ||
		       moduleName.Equals("Nvda.Graphics.Interception.dll", StringComparison.OrdinalIgnoreCase);
	}
}
