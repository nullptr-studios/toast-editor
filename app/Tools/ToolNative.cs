/**
 * @file ToolNative.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Calls an extension's native exports from a tool panel, on the engine's tick thread
 * @ingroup editor_tools
 */

using System;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using editor.Extensions;

namespace editor.Tools;

/**
 * @brief Signature of a `const char* fn()` export
 * @return Pointer to UTF-8 text owned by the native side; it must stay valid until the next call
 * @ingroup editor_tools
 */
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate IntPtr NativeTextFn();

/**
 * @brief Signature of a `void fn(int on)` export
 * @param on  1 or 0
 * @ingroup editor_tools
 */
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void NativeFlagFn(int on);

/**
 * @brief Bridge from a tool view model to its extension's native library
 *
 * Every call runs on the engine's tick thread through IEditorHost.OnTickThread,
 * so the native side can read its world without locks. A missing export, no
 * engine, or an engine that's shutting down (InvalidOperationException) is
 * skipped quietly and the text methods return null.
 *
 * @code
 * static readonly ToolNative s_native = new(() => PhysicsExtension.Host, "physics tool");
 * var json = await s_native.TextAsync("toast_physics_perf_snapshot");
 * s_native.Flag("toast_physics_perf_active", true);
 * @endcode
 *
 * @param host  Returns the current editor host, or null when the extension isn't loaded
 * @param name  Prefix for warnings, e.g. "physics tool"
 * @ingroup editor_tools
 * @see ToolViewModel
 */
public sealed class ToolNative(Func<IEditorHost?> host, string name) {
	private static readonly JsonSerializerOptions s_snakeCase = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

	/**
	 * @brief Calls a `const char*` export and copies its UTF-8 text
	 *
	 * The call is queued from a pool thread, so the UI never waits on a tick.
	 *
	 * @param export  Export name in the extension's native library
	 * @return The text, or null when there's no engine, no such export, or the engine is closing
	 */
	public Task<string?> TextAsync(string export) {
		if (host() is not { } editor) return Task.FromResult<string?>(null);
		return Task.Run(() => {
			try {
				return editor.OnTickThread(() => editor.Export<NativeTextFn>(export) is { } fn ? Marshal.PtrToStringUTF8(fn()) : null);
			} catch (InvalidOperationException) {
				// the engine is shutting down
				return null;
			}
		});
	}

	/**
	 * @brief Calls a `const char*` export and parses the JSON it returns
	 *
	 * Parse errors are logged as a warning prefixed with the tool name and
	 * return null rather than throwing.
	 *
	 * @tparam T        Type to read
	 * @param export    Export name
	 * @param options   JSON options; snake_case names when null
	 * @return The value, or null
	 */
	public async Task<T?> JsonAsync<T>(string export, JsonSerializerOptions? options = null) where T : class {
		var text = await TextAsync(export);
		if (text is null) return null;
		try {
			return JsonSerializer.Deserialize<T>(text, options ?? s_snakeCase);
		} catch (JsonException e) {
			host()?.LogWarning($"{name}: {e.Message}");
			return null;
		}
	}

	/**
	 * @brief Calls a `void(int)` export, for switches such as "collect only while the tool is open"
	 *
	 * Unlike TextAsync this waits for the tick thread on the calling thread.
	 *
	 * @param export  Export name
	 * @param on      Sent as 1 or 0
	 */
	public void Flag(string export, bool on) => Call<NativeFlagFn>(export, fn => fn(on ? 1 : 0));

	/**
	 * @brief Calls any other export on the tick thread, waits for it on the calling thread
	 * @tparam T       Delegate type, declared with `[UnmanagedFunctionPointer(CallingConvention.Cdecl)]`
	 * @param export   Export name
	 * @param invoke   Calls the resolved function pointer; skipped when the export is missing
	 */
	public void Call<T>(string export, Action<T> invoke) where T : Delegate {
		if (host() is not { } editor) return;
		try {
			editor.OnTickThread(() => {
				if (editor.Export<T>(export) is { } fn) invoke(fn);
				return 0;
			});
		} catch (InvalidOperationException) {
			// the engine is shutting down
		}
	}
}
