/**
 * @file Events.cs
 * @author Xein
 * @date 15 Jun 2026
 * @brief Protobuf event transport between the C# editor and the engine's event bus
 * @ingroup editor_engine
 */

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Google.Protobuf;

namespace editor.Engine;

/**
 * @brief Static bridge to the engine's `events_*` C ABI for protobuf events
 *
 * The engine only knows an event by the full protobuf name a C++ module
 * registered with `TOAST_PROTO_EVENT(...)`. Send() serializes the message and
 * hands the bytes to `events_send`, which parses them back into the C++ event
 * and queues it. The queue is drained by `event::pollEvents()` inside
 * `toast_tick()`, so a sent event is seen on the tick thread during the next
 * tick, never synchronously.
 *
 * Receiving goes through Listener, which wraps one native listener handle.
 * Each subscription gets a ulong id that we pass to the engine as the
 * callback's `user_data`; OnNativeEvent() uses it to find the managed handler
 * in #Subscribers. Most code should use Listener and never call the internal
 * members here.
 *
 * @code
 * Events.Send(new RequestHierarchyUpdate());
 * @endcode
 *
 * @ingroup editor_engine
 * @see @ref arch_ffi, @ref manual_events
 */
public static partial class Events {
	private static readonly ConcurrentDictionary<ulong, Subscription> Subscribers = new();

	private static ulong m_nextId;

	/**
	 * @brief Serializes @p message and queues it on the engine's event bus
	 *
	 * The C++ side has to have registered the type with `TOAST_PROTO_EVENT`,
	 * otherwise the engine doesn't know the name and the call returns -1.
	 * Delivery happens on the tick thread during the next `toast_tick()`.
	 *
	 * @tparam T       Generated protobuf message type
	 * @param message  Event to send
	 * @return 0 when queued, -1 when no C++ module registered the type, -2 when the C++ side couldn't parse the bytes
	 * @threadsafe
	 */
	public static unsafe int Send<T>(T message) where T : IMessage<T> {
		var data = message.ToByteArray();
		fixed (byte* ptr = data) {
			return events_send(message.Descriptor.FullName, ptr, (uint)data.Length);
		}
	}

	/**
	 * @brief Creates a native listener and returns its handle, handles start at 1
	 * @return The new handle
	 */
	internal static uint CreateListener() {
		return events_listener_create();
	}

	/**
	 * @brief Destroys a native listener, dropping all of its subscriptions on the C++ side
	 * @param handle  Listener handle
	 */
	internal static void DestroyListener(uint handle) {
		events_listener_destroy(handle);
	}

	/**
	 * @brief Drops the managed half of a subscription without telling the engine
	 * @param id  Subscription id
	 */
	internal static void ForgetSubscription(ulong id) {
		Subscribers.TryRemove(id, out _);
	}

	/**
	 * @brief Subscribes @p handler to events of type @p T on a native listener
	 *
	 * Fails (returns 0) when the engine has no registered event with that
	 * protobuf name, which usually means the C++ module that owns the event
	 * isn't loaded yet.
	 *
	 * @tparam T        Generated protobuf message type
	 * @param handle    Listener handle from CreateListener()
	 * @param handler   Called on the tick thread, return true to consume the event so lower-priority subscribers don't see it
	 * @param priority  Higher runs first
	 * @return The subscription id, or 0 on failure
	 */
	internal static unsafe ulong ListenerSubscribe<T>(uint handle, Func<T, bool> handler, sbyte priority)
		where T : IMessage<T>, new() {
		var d = new T().Descriptor;
		// register in Subscribers before calling into the engine so there's no window
		// where a callback fires and finds nothing to dispatch to
		var id = Interlocked.Increment(ref m_nextId);
		Subscribers[id] = new Subscription(d.Parser, msg => handler((T)msg));
		if (events_listener_subscribe(handle, d.FullName, &OnNativeEvent, (void*)id, priority) != 0) {
			Subscribers.TryRemove(id, out _);
			return 0;
		}

		return id;
	}

	/**
	 * @brief Removes a subscription on both sides
	 * @param handle  Listener handle
	 * @param name    Full protobuf name of the event
	 * @param id      Subscription id from ListenerSubscribe()
	 */
	internal static void ListenerUnsubscribe(uint handle, string name, ulong id) {
		events_listener_unsubscribe(handle, name);
		Subscribers.TryRemove(id, out _);
	}

	/**
	 * @brief Native callback for every managed subscription
	 *
	 * The engine passes the subscription id back as @p userData; we look the
	 * handler up in #Subscribers, parse the bytes and call it. Exceptions are
	 * swallowed and count as "not consumed", because an exception can't cross
	 * back into C++.
	 *
	 * @param name      Protobuf type name (unused, the id already says which handler)
	 * @param data      Serialized message
	 * @param size      Byte count of @p data
	 * @param userData  Subscription id cast to a pointer
	 * @return 1 if the handler consumed the event, 0 otherwise
	 */
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static unsafe int OnNativeEvent(byte* name, byte* data, uint size, void* userData) {
		try {
			var id = (ulong)userData;
			if (!Subscribers.TryGetValue(id, out var subscription)) return 0;

			var span = new ReadOnlySpan<byte>(data, (int)size);
			var message = subscription.Parser.ParseFrom(span);
			return subscription.Handler(message) ? 1 : 0;
		} catch {
			return 0;
		}
	}

	/**
	 * @brief Engine export, see `toast/ffi/events.h`
	 * @return New listener handle
	 */
	[LibraryImport("toast_engine")]
	private static partial uint events_listener_create();

	/**
	 * @brief Engine export
	 * @param handle  Listener to destroy
	 */
	[LibraryImport("toast_engine")]
	private static partial void events_listener_destroy(uint handle);

	/**
	 * @brief Engine export; subscribes a C callback to a registered proto event
	 * @param handle     Listener handle
	 * @param name       Full protobuf name
	 * @param callback   Always &OnNativeEvent
	 * @param user_data  Subscription id
	 * @param priority   Higher runs first
	 * @return 0 on success, -1 for an unknown listener or event name
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static unsafe partial int events_listener_subscribe(
		uint handle, string name, delegate* unmanaged[Cdecl]<byte*, byte*, uint, void*, int> callback, void* user_data,
		sbyte priority);

	/**
	 * @brief Engine export
	 * @param handle  Listener handle
	 * @param name    Full protobuf name
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial void events_listener_unsubscribe(uint handle, string name);

	/**
	 * @brief Engine export; parses @p data as the named event and queues it
	 * @param name  Full protobuf name
	 * @param data  Serialized message
	 * @param size  Byte count
	 * @return 0 when queued, -1 for an unknown name, -2 when parsing failed
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static unsafe partial int events_send(string name, byte* data, uint size);

	/**
	 * @brief Managed half of one subscription
	 * @param Parser   Parser for the event's message type
	 * @param Handler  Type-erased handler; returns true to consume
	 * @return The new subscription record
	 */
	private sealed record Subscription(MessageParser Parser, Func<IMessage, bool> Handler);
}
