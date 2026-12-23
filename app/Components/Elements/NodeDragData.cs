/**
 * @file NodeDragData.cs
 * @author Xein
 * @date 24 Jun 2026
 * @brief Drag-and-drop format for scene nodes
 * @ingroup editor_components
 */

using Avalonia.Input;
using editor.Workspace;

namespace editor.Components.Elements;

/**
 * @brief Holds the in-process drag format used when a hierarchy node is dragged, for example onto a NodeBox
 * @see AssetDragData for the asset equivalent.
 * @ingroup editor_components
 */
public static class NodeDragData {
	public static readonly DataFormat<HierarchyElement> Format =
		DataFormat.CreateInProcessFormat<HierarchyElement>("toast-node");
}
