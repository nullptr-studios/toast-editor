/**
 * @file HierarchyRowPress.cs
 * @author Xein
 * @date 11 Nov 2026
 * @brief Tells a click on a tree row apart from the start of a drag
 * @ingroup editor_workspace
 */

using Avalonia;
using Avalonia.Input;

namespace editor.Workspace;

/**
 * @brief Remembers a pointer press on a row until it turns into a drag or a click
 *
 * A press becomes a drag once the pointer moves 4 px with the left button held; releasing before that is a
 * click. Keeping @p wasSelected lets the hierarchy delay "select only this row" until release, so you can
 * drag a multi-selection without collapsing it on press.
 * @tparam TRow Row view-model type
 * @ingroup editor_workspace
 */
public sealed class HierarchyRowPress<TRow> where TRow : class {
	private const double DragThreshold = 4;
	// Doxygen's C# parser reads named tuple types as separate members, so the tuple-typed members are
	// kept out of the generated docs. Their comments still apply.
	private (TRow Row, PointerPressedEventArgs Args, Point Start, bool WasSelected)? m_press;

	/**
	 * @brief Starts tracking a press
	 * @param row         Row under the pointer
	 * @param args        The press event; kept because Avalonia's DoDragDrop needs it
	 * @param relativeTo  Visual the start position is measured in
	 * @param wasSelected Whether the row was already selected before the press
	 */
	public void Begin(TRow row, PointerPressedEventArgs args, Visual relativeTo, bool wasSelected) =>
		m_press = (row, args, args.GetPosition(relativeTo), wasSelected);

	/**
	 * @brief Returns the press if the pointer has now moved far enough to start a drag, and forgets it
	 * @param args       Current move event
	 * @param relativeTo Same visual as in Begin()
	 * @return Row and original press args, or null if it isn't a drag (yet)
	 */
	public (TRow Row, PointerPressedEventArgs Args)? TakeDrag(PointerEventArgs args, Visual relativeTo) {
		if (m_press is not { } press || !args.GetCurrentPoint(relativeTo).Properties.IsLeftButtonPressed) return null;
		var delta = args.GetPosition(relativeTo) - press.Start;
		if (delta.X * delta.X + delta.Y * delta.Y < DragThreshold * DragThreshold) return null;
		Clear();
		return (press.Row, press.Args);
	}

	/**
	 * @brief Returns the pending press as a click on release, and forgets it
	 * @param args Release event; only left-button releases count
	 * @return Row and whether it was selected before the press, or null
	 */
	public (TRow Row, bool WasSelected)? TakeClick(PointerReleasedEventArgs args) {
		var press = m_press;
		Clear();
		return args.InitialPressMouseButton == MouseButton.Left && press is { } click ? (click.Row, click.WasSelected) : null;
	}

	public void Clear() => m_press = null;
}
