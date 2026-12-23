/**
 * @file ArrayItemDragData.cs
 * @author Xein
 * @date 24 Jun 2026
 * @brief Drag payload for reordering ArrayBox rows, plus the small row interfaces ArrayBox looks for on its items
 * @ingroup editor_components
 */

using System.Collections;
using Avalonia.Input;

namespace editor.Components.Elements;

/**
 * @brief Row being dragged inside an ArrayBox
 * @param Owner ArrayBox the drag started in, drops into any other ArrayBox are refused
 * @param Item The list element being moved
 * @return The payload (doxygen reads positional records as functions)
 * @ingroup editor_components
 */
public record ArrayDragRef(ArrayBox Owner, object Item);

/**
 * @brief In-process drag format for ArrayBox row reordering
 * @ingroup editor_components
 */
public static class ArrayItemDragData {
	public static readonly DataFormat<ArrayDragRef> Format =
		DataFormat.CreateInProcessFormat<ArrayDragRef>("toast-array-item");
}

/**
 * @brief Implemented by ArrayBox items that want their editor on its own line under the row header
 *
 * By default ArrayBox puts the whole templated row between the drag grip and the remove button. When
 * this returns true and the item's template builds a StackPanel with more than one child, ArrayBox
 * moves the first child (usually the name or header) next to the grip and puts the rest on a line
 * below, full width. Nested arrays and objects use it so their editors aren't squeezed.
 * @ingroup editor_components
 */
public interface IRowSplittable {
	bool ShouldSplitRow { get; }
}

/**
 * @brief Implemented by ArrayBox items that can hide themselves, for example when a filter is on
 *
 * ArrayBox listens for PropertyChanged on `RowVisible` and toggles the row container to match.
 * @ingroup editor_components
 */
public interface IRowVisible {
	bool RowVisible { get; }
}

/**
 * @brief Implemented by ArrayBox items that are struct elements: rows with child fields and no value of their own
 *
 * ArrayBox builds these as a `Bg3` card: the first key goes next to the grip and remove button, the
 * other keys stack under it, each templated on its own. Each key can hide itself through IRowVisible.
 * @ingroup editor_components
 */
public interface IStructRow {
	bool IsStructRow { get; }
	IList StructKeys { get; }
}
