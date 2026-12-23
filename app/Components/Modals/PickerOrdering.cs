/**
 * @file PickerOrdering.cs
 * @author Xein
 * @date 31 Jul 2026
 * @brief Shared name ordering for picker lists
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace editor.Components.Modals;

/**
 * @brief Case-insensitive name order with an ordinal tiebreak, and folder-first ordering, for sorting and sorted inserts
 * @ingroup editor_components
 */
internal static class PickerOrdering {
	/**
	 * @param left   First name
	 * @param right  Second name
	 * @return Case-insensitive order; names differing only in case fall back to ordinal so the order is stable
	 */
	public static int CompareNames(string left, string right) {
		var result = StringComparer.OrdinalIgnoreCase.Compare(left, right);
		return result != 0 ? result : StringComparer.Ordinal.Compare(left, right);
	}

	/**
	 * @tparam T     Item type
	 * @param items  Items
	 * @param name   Name selector
	 * @return Items in CompareNames() order
	 */
	public static IOrderedEnumerable<T> ByName<T>(IEnumerable<T> items, Func<T, string> name) {
		return items.OrderBy(name, StringComparer.OrdinalIgnoreCase)
			.ThenBy(name, StringComparer.Ordinal);
	}

	/**
	 * @brief Inserts after every item that sorts at or before it (linear scan)
	 * @tparam T     Item type
	 * @param items  Sorted collection
	 * @param item   New item
	 * @param name   Name selector
	 */
	public static void InsertByName<T>(ObservableCollection<T> items, T item, Func<T, string> name) {
		var index = 0;
		while (index < items.Count && CompareNames(name(items[index]), name(item)) <= 0) index++;
		items.Insert(index, item);
	}

	/**
	 * @param leftFolder   Left is a folder
	 * @param leftName     Left name
	 * @param rightFolder  Right is a folder
	 * @param rightName    Right name
	 * @return Folders before files, then CompareNames()
	 */
	public static int CompareFolderFirst(bool leftFolder, string leftName, bool rightFolder, string rightName) {
		if (leftFolder != rightFolder) return leftFolder ? -1 : 1;
		return CompareNames(leftName, rightName);
	}

	/**
	 * @brief Sorted insert by CompareFolderFirst()
	 * @tparam T        Item type
	 * @param items     Sorted collection
	 * @param item      New item
	 * @param isFolder  Folder test
	 * @param name      Name selector
	 */
	public static void InsertFolderFirst<T>(
		ObservableCollection<T> items, T item,
		Func<T, bool> isFolder, Func<T, string> name) {
		var index = 0;
		while (index < items.Count &&
		       CompareFolderFirst(isFolder(items[index]), name(items[index]), isFolder(item), name(item)) <= 0)
			index++;
		items.Insert(index, item);
	}
}
