/**
 * @file EditorHostWindow.cs
 * @author Xein
 * @date 2 Aug 2026
 * @brief Borderless window for panels torn out of the main dock
 * @ingroup editor_workspace
 */

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Dock.Avalonia.Controls;

namespace editor.Workspace;

/**
 * @brief Floating dock window without a system title bar; you drag it by its tab strip
 *
 * DockFactory hands these out for floated tool panels. The empty part of a tab strip acts as the title
 * bar; tabs and buttons keep their normal behavior, so dragging a tab still re-docks it.
 * @ingroup editor_workspace
 */
public class EditorHostWindow : HostWindow {
	public EditorHostWindow() {
		ExtendClientAreaToDecorationsHint = true;
		ExtendClientAreaTitleBarHeightHint = -1;
		WindowDecorations = WindowDecorations.BorderOnly;
	}

	/**
	 * @brief Starts a window move on a left press over an empty part of a tab strip
	 * @param e Press event; marked handled when the move starts
	 */
	protected override void OnPointerPressed(PointerPressedEventArgs e) {
		base.OnPointerPressed(e);
		if (e.Handled) return;
		if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		if (!IsWindowDragArea(e.Source as Visual)) return;

		e.Handled = true;
		BeginMoveDrag(e);
	}

	/**
	 * @brief Walks up from @p source: a button or tab item first means no, a tab strip first means yes
	 * @param source Visual under the pointer
	 * @return True if pressing there should move the window
	 */
	private static bool IsWindowDragArea(Visual? source) {
		for (var visual = source; visual is not null; visual = visual.GetVisualParent())
			switch (visual) {
				case Button:
				case ToolTabStripItem:
				case DocumentTabStripItem:
					return false;
				case ToolTabStrip:
				case DocumentTabStrip:
					return true;
			}

		return false;
	}
}
