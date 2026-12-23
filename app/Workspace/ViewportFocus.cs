/**
 * @file ViewportFocus.cs
 * @author Xein
 * @date 27 Sep 2026
 * @brief Tracks which detached viewport, if any, currently gets the engine's rendered frame
 * @ingroup editor_workspace
 */

namespace editor.Workspace;

/**
 * @brief Global owner of the engine frame when an editor window shows a viewport outside the dock
 *
 * The engine renders one viewport image at a time. Extension editors with their own viewport window (the voxel
 * and detail-texture editors in mafia-voxels) set #DetachedOwner to their workspace handle and put a
 * ViewportControl with `Detached="True"` in their window. While it's non-zero, the docked viewports stop
 * presenting. MainWindowViewModel::ReclaimEngine() sets it back to 0 when the main window wants the frame again.
 * @mainthread
 * @ingroup editor_workspace
 */
public static class ViewportFocus {
	public static ulong DetachedOwner { get; set; }
}
