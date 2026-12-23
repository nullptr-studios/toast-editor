/**
 * @file Listener.cs
 * @author Xein
 * @date 15 Jun 2026
 * @brief Managed wrapper over one native event listener
 * @ingroup editor_engine
 */

using System;
using System.Collections.Generic;
using Avalonia.Threading;
using Google.Protobuf;

namespace editor.Engine;

/**
 * @brief Receives protobuf events from the engine; one subscription per event type
 *
 * Handlers run on the engine's tick thread, inside `toast_tick()`, because
 * that's where the engine drains its event queue. Don't touch Avalonia
 * controls from a plain Subscribe() handler; use SubscribeOnUiThread(), which
 * posts to the dispatcher for you.
 *
 * Subscribing only works once the C++ module that registered the event (with
 * `TOAST_PROTO_EVENT`) is loaded. If it isn't, Subscribe() silently does
 * nothing, so create listeners after ToastEngine is up, typically in
 * editor::Extensions::IEditorExtension::Register().
 *
 * Keep a reference to the listener for as long as you want events. Disposing
 * it (or letting the finalizer run) destroys the native listener and all of
 * its subscriptions.
 *
 * @code
 * var listener = new Listener();
 * listener.SubscribeOnUiThread<ExtensionsChanged>(_ => RefreshMyPanel());
 * listener.Subscribe<ExitApplication>(_ => Log.Info("engine is closing"));
 * // later
 * listener.Dispose();
 * @endcode
 *
 * @ingroup editor_engine
 * @see Events, @ref arch_ffi
 */
public sealed class Listener : IDisposable {
	private readonly uint m_handle;
	private readonly Dictionary<string, ulong> m_subs = new();
	private bool m_disposed;

	public Listener() {
		m_handle = Events.CreateListener();
	}

	public void Dispose() {
		if (m_disposed) return;
		m_disposed = true;
		Events.DestroyListener(m_handle);
		foreach (var id in m_subs.Values) Events.ForgetSubscription(id);
		m_subs.Clear();
		GC.SuppressFinalize(this);
	}

	~Listener() {
		Dispose();
	}

	/**
	 * @brief Subscribes to @p T, replacing any earlier subscription for the same type
	 * @tparam T        Generated protobuf message type registered on the C++ side
	 * @param handler   Runs on the tick thread, return true to consume the event
	 * @param priority  Higher runs first, against C++ subscribers too
	 */
	public void Subscribe<T>(Func<T, bool> handler, sbyte priority = 0) where T : IMessage<T>, new() {
		var name = new T().Descriptor.FullName;
		if (m_subs.ContainsKey(name)) Unsubscribe<T>(); // replace existing sub for same type
		var id = Events.ListenerSubscribe(m_handle, handler, priority);
		if (id != 0) m_subs[name] = id;
	}

	/**
	 * @brief Subscribes a handler that never consumes the event
	 * @tparam T        Generated protobuf message type
	 * @param handler   Runs on the tick thread
	 * @param priority  Higher runs first
	 */
	public void Subscribe<T>(Action<T> handler, sbyte priority = 0) where T : IMessage<T>, new() {
		Subscribe<T>(e => {
			handler(e);
			return false;
		}, priority);
	}

	/**
	 * @brief Subscribes a handler that runs on the Avalonia UI thread
	 *
	 * The tick thread only posts the call, so the handler runs a little later
	 * and can't consume the event.
	 *
	 * @tparam T        Generated protobuf message type
	 * @param handler   Runs on the UI thread
	 * @param priority  Higher runs first
	 */
	public void SubscribeOnUiThread<T>(Action<T> handler, sbyte priority = 0) where T : IMessage<T>, new() {
		Subscribe<T>(e => {
			Dispatcher.UIThread.Post(() => handler(e));
			return false;
		}, priority);
	}

	/**
	 * @brief Drops the subscription for @p T, if there is one
	 * @tparam T  Protobuf message type
	 */
	public void Unsubscribe<T>() where T : IMessage<T>, new() {
		var name = new T().Descriptor.FullName;
		if (m_subs.Remove(name, out var id)) Events.ListenerUnsubscribe(m_handle, name, id);
	}
}
