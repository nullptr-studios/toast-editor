/**
 * @file HierarchyTree.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief Picker window over the scene hierarchy
 * @ingroup editor_components
 */

using System.Collections.Generic;
using editor.Workspace;

namespace editor.Components.Modals;

/**
 * @brief PickerWindow over HierarchyPickerViewModel; returns the chosen node's uid, NodeBox opens this
 * @ingroup editor_components
 */
public class HierarchyTree : PickerWindow {
	/**
	 * @brief Builds the picker
	 * @param roots Top-level nodes to show
	 * @param exclude Node that, with its subtree, can't be picked (for reparenting, so a node can't pick itself or a child); still shown, dimmed
	 * @param allowedType Only nodes of this type or a subtype can be picked; others show dimmed to 40% for context
	 */
	public HierarchyTree(
		IEnumerable<HierarchyElement> roots, HierarchyElement? exclude = null,
		string? allowedType = null)
		: base(new HierarchyPickerViewModel(roots, exclude, allowedType)) { }
}
