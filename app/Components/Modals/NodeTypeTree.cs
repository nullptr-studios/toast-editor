/**
 * @file NodeTypeTree.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief Picker window for choosing a node type, as used by "Add node"
 * @ingroup editor_components
 */

namespace editor.Components.Modals;

/**
 * @brief PickerWindow over NodeTypePickerViewModel; returns the chosen type name
 *
 * @code
 * var type = await new NodeTypeTree().ShowDialog<string?>(owner);
 * @endcode
 * @ingroup editor_components
 */
public class NodeTypeTree : PickerWindow {
	public NodeTypeTree() : base(new NodeTypePickerViewModel()) { }
}
