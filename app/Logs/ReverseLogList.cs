/**
 * @file ReverseLogList.cs
 * @author Xein
 * @date 28 Jul 2026
 * @brief Read-only, newest-first view over a list of log entries, for the virtualized log table
 * @ingroup editor_logs
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;

namespace editor.Logger;

/**
 * @brief Presents an oldest-first list in reverse without copying it
 *
 * The panel shows the newest line on top, but appending is cheap only at the
 * end of a List. This wrapper keeps the list oldest-first and flips the
 * index on read. It implements the non-generic IList because that's what
 * Avalonia's ItemsControl uses for fast indexed, virtualized access.
 *
 * It only ever raises Reset. Every mutating IList member throws
 * NotSupportedException; change contents with ResetTo().
 *
 * @mainthread
 * @ingroup editor_logs
 */
public sealed class ReverseLogList : IList, IReadOnlyList<LogEntry>, INotifyCollectionChanged {
	private List<LogEntry> m_items = []; // oldest to newest

	public int Count => m_items.Count;

	IEnumerator IEnumerable.GetEnumerator() {
		return GetEnumerator();
	}

	/**
	 * @brief Indexed read for the ItemsControl; setting throws
	 * @param index  Display index, 0 is newest
	 */
	object? IList.this[int index] {
		get => this[index];
		set => throw new NotSupportedException();
	}

	bool IList.IsFixedSize => false;
	bool IList.IsReadOnly => true;
	bool ICollection.IsSynchronized => false;
	object ICollection.SyncRoot => this;

	/**
	 * @brief Not supported
	 * @param value  Ignored
	 * @return Never returns
	 */
	int IList.Add(object? value) {
		throw new NotSupportedException();
	}

	/**
	 * @brief Not supported
	 * @return Nothing (void; doxygen misreads explicit interface members)
	 */
	void IList.Clear() {
		throw new NotSupportedException();
	}

	/**
	 * @brief Not supported
	 * @param index  Ignored
	 * @param value  Ignored
	 * @return Nothing (void)
	 */
	void IList.Insert(int index, object? value) {
		throw new NotSupportedException();
	}

	/**
	 * @brief Not supported
	 * @param value  Ignored
	 * @return Nothing (void)
	 */
	void IList.Remove(object? value) {
		throw new NotSupportedException();
	}

	/**
	 * @brief Not supported
	 * @param index  Ignored
	 * @return Nothing (void)
	 */
	void IList.RemoveAt(int index) {
		throw new NotSupportedException();
	}

	/**
	 * @brief Linear search for an entry
	 * @param value  Candidate
	 * @return True if it's a LogEntry in the list
	 */
	bool IList.Contains(object? value) {
		return value is LogEntry e && m_items.Contains(e);
	}

	/**
	 * @brief Display index of an entry, searching from the newest end; used to keep selection across resets
	 * @param value  Candidate
	 * @return Display index, or -1
	 */
	int IList.IndexOf(object? value) {
		if (value is not LogEntry e) return -1;
		var i = m_items.LastIndexOf(e);
		return i < 0 ? -1 : m_items.Count - 1 - i;
	}

	/**
	 * @brief Copies newest-first into an array
	 * @param array  Destination
	 * @param index  Start position in @p array
	 * @return Nothing (void)
	 */
	void ICollection.CopyTo(Array array, int index) {
		for (var i = 0; i < Count; i++) array.SetValue(this[i], index + i);
	}

	public event NotifyCollectionChangedEventHandler? CollectionChanged;

	/**
	 * @brief Entry at a display index; 0 is the newest
	 * @param index  Display index
	 */
	public LogEntry this[int index] => m_items[m_items.Count - 1 - index];

	public IEnumerator<LogEntry> GetEnumerator() {
		for (var i = m_items.Count - 1; i >= 0; i--) yield return m_items[i];
	}

	/**
	 * @brief Replaces the contents and raises Reset
	 * @param oldestFirst  New rows, oldest first, taken by reference, not copied; don't modify it afterwards
	 */
	public void ResetTo(List<LogEntry> oldestFirst) {
		m_items = oldestFirst;
		CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
	}
}
