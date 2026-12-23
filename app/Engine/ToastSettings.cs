/**
 * @file ToastSettings.cs
 * @author dario
 * @date 05 Sep 2026
 * @brief C# view of the engine's settings registry: list, read, write, save and bake settings
 * @ingroup editor_engine
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace editor.Engine;

/**
 * @brief Value type of a setting; mirrors the engine's enum, so the numbers matter
 * @ingroup editor_engine
 */
public enum SettingType {
	Bool = 0,
	Int = 1,
	Float = 2,
	String = 3,
	Vec2 = 4,
	Vec3 = 5,
	Vec4 = 6,
	Quat = 7,

	Asset = 8
}

/**
 * @brief Display section of a setting, only User also changes where it's stored
 * @ingroup editor_engine
 */
public enum SettingKind {
	Normal = 0,
	Advanced = 1,
	Debug = 2,
	User = 3,
	Hidden = 4
}

/**
 * @brief Everything the settings UI needs to draw one setting
 * @ingroup editor_engine
 * @see @ref manual_settings, @ref editor_settings
 */
public sealed class SettingDescriptor {
	public required string Key { get; init; }
	public required string Label { get; init; }
	public required string Category { get; init; }
	public required string Description { get; init; }
	public required SettingType Type { get; init; }
	public double Min { get; init; }
	public double Max { get; init; }
	public double Step { get; init; }
	public IReadOnlyList<string> Options { get; init; } = [];
	public bool RequiresRestart { get; init; }
	public bool Hidden { get; init; }
	public SettingKind Kind { get; init; }
	public bool IsArray { get; init; }

	public SettingType ValueType { get; init; }

	public string AssetType { get; init; } = string.Empty;

	public string Unit { get; init; } = string.Empty;

	public bool HasRange => Math.Abs(Max - Min) > double.Epsilon;

	public bool IsEnum => Type == SettingType.Int && Options.Count > 0;
}

/**
 * @brief Blittable copy of the engine's `ToastSettingDesc`; strings point into engine memory
 * @ingroup editor_engine
 */
[StructLayout(LayoutKind.Sequential)]
internal struct ToastSettingDesc {
	public IntPtr key;
	public IntPtr label;
	public IntPtr category;
	public IntPtr description;
	public int type;
	public double min;
	public double max;
	public double step;
	public int optionCount;
	public int requiresRestart;
	public int hidden;
	public int kind;
	public int isArray;
	public int valueType;
}

/**
 * @brief Static wrapper over the engine's `toast_settings_*` exports
 *
 * The engine owns every setting: C++ modules register them, and each value
 * lives in layers (project `config://<group>.toml`, this machine's saved
 * layer, and the runtime layer). This class only forwards. Calls go straight
 * into the DLL on the calling thread, with no OnTickThread() hop. Writes are
 * requests the engine's settings registry applies; Save(), SaveGroup() and
 * Restore() block for up to 2 seconds waiting for that apply.
 *
 * Two ways to read a value: the typed getters (GetBool(), GetFloat()...) or
 * the text form (GetText()/SetText()) that the settings page uses for every
 * type, including vectors and arrays.
 *
 * @code
 * var gravity = ToastSettings.Number("physics.gravity", -9.81);
 * if (!ToastSettings.SetText("physics.gravity", "-12", out var error)) Log.Warn(error);
 * ToastSettings.Save();
 * @endcode
 *
 * @ingroup editor_engine
 * @see @ref manual_settings
 */
public static partial class ToastSettings {
	private const string EngineLib = "toast_engine";

	/**
	 * @brief Reads every registered setting's descriptor, order follows the engine's registration order
	 * @return Descriptors
	 */
	public static List<SettingDescriptor> Enumerate() {
		var count = toast_settings_count();
		var result = new List<SettingDescriptor>(count);

		for (var i = 0; i < count; i++) {
			if (toast_settings_get_desc(i, out var desc) == 0) continue;

			var options = new List<string>(desc.optionCount);
			for (var o = 0; o < desc.optionCount; o++) {
				var option = toast_settings_get_option(i, o);
				options.Add(option == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(option) ?? string.Empty);
			}

			result.Add(new SettingDescriptor {
				Key = Marshal.PtrToStringUTF8(desc.key) ?? string.Empty,
				Label = Marshal.PtrToStringUTF8(desc.label) ?? string.Empty,
				Category = Marshal.PtrToStringUTF8(desc.category) ?? string.Empty,
				Description = Marshal.PtrToStringUTF8(desc.description) ?? string.Empty,
				Type = (SettingType)desc.type,
				Min = desc.min,
				Max = desc.max,
				Step = desc.step,
				Options = options,
				RequiresRestart = desc.requiresRestart != 0,
				Hidden = desc.hidden != 0,
				Kind = (SettingKind)desc.kind,
				IsArray = desc.isArray != 0,
				ValueType = (SettingType)desc.valueType,
				AssetType = Marshal.PtrToStringUTF8(toast_settings_get_asset_type(i)) ?? string.Empty,
				Unit = Marshal.PtrToStringUTF8(toast_settings_get_unit(i)) ?? string.Empty
			});
		}

		return result;
	}

	/**
	 * @brief Current bool value; false for an unknown key
	 * @param key  Dotted key
	 * @return Value
	 */
	public static bool GetBool(string key) => toast_settings_get_bool(key) != 0;

	/**
	 * @brief Current int value; 0 for an unknown key
	 * @param key  Dotted key
	 * @return Value
	 */
	public static long GetInt(string key) => toast_settings_get_int(key);

	/**
	 * @brief Current float value; 0 for an unknown key
	 * @param key  Dotted key
	 * @return Value
	 */
	public static double GetFloat(string key) => toast_settings_get_float(key);

	/**
	 * @brief Current string value, copied out of engine memory
	 * @param key  Dotted key
	 * @return Value, "" when unknown
	 */
	public static string GetString(string key) {
		var ptr = toast_settings_get_string(key);
		return ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
	}

	/**
	 * @brief Sets a bool in the authoring layer, silently ignored for unknown keys
	 * @param key    Dotted key
	 * @param value  New value
	 */
	public static void SetBool(string key, bool value) => toast_settings_set_bool(key, value ? 1 : 0);

	/**
	 * @brief Sets an int
	 * @param key    Dotted key
	 * @param value  New value
	 */
	public static void SetInt(string key, long value) => toast_settings_set_int(key, value);

	/**
	 * @brief Sets a float
	 * @param key    Dotted key
	 * @param value  New value
	 */
	public static void SetFloat(string key, double value) => toast_settings_set_float(key, value);

	/**
	 * @brief Sets a string
	 * @param key    Dotted key
	 * @param value  New value
	 */
	public static void SetString(string key, string value) => toast_settings_set_string(key, value);

	/**
	 * @brief Current value as TOML-ish text (`true`, `1.5`, `[1, 2, 3]`)
	 * @param key  Dotted key
	 * @return Text, "" when unknown
	 */
	public static string GetText(string key) => Read(toast_settings_get_text(key));

	/**
	 * @brief Declared default as text, for the "reset" hint
	 * @param key  Dotted key
	 * @return Text
	 */
	public static string GetDefaultText(string key) => Read(toast_settings_get_default_text(key));

	/**
	 * @brief Parses @p text with the setting's own type and sets it
	 * @param key    Dotted key
	 * @param text   Value in the same form GetText() returns
	 * @param error  Engine's message when parsing or validation failed, "" on success
	 * @return True when the value was accepted
	 */
	public static bool SetText(string key, string text, out string error) {
		var ok = toast_settings_set_text(key, text) != 0;
		error = ok ? string.Empty : Read(toast_settings_last_error());
		return ok;
	}

	/**
	 * @brief GetText() parsed as a double
	 * @param key       Dotted key
	 * @param fallback  Returned when unset or not a number
	 * @return Value
	 */
	public static double Number(string key, double fallback) {
		return double.TryParse(GetText(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;
	}

	/**
	 * @brief GetText() read as `true`/`false`
	 * @param key       Dotted key
	 * @param fallback  Returned for anything else
	 * @return Value
	 */
	public static bool Flag(string key, bool fallback) {
		return GetText(key) switch {
			"true" => true,
			"false" => false,
			_ => fallback
		};
	}

	/**
	 * @brief True when the setting has a value in the authoring layer, i.e. differs from what it would inherit
	 * @param key  Dotted key
	 * @return Override state
	 */
	public static bool IsOverridden(string key) => toast_settings_is_overridden(key) != 0;

	/**
	 * @brief Copies an engine-owned UTF-8 string
	 * @param ptr  Pointer or zero
	 * @return Text, "" for zero
	 */
	private static string Read(IntPtr ptr) => ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;

	/**
	 * @brief Clears the setting's value in its authoring layer so it inherits again
	 * @param key  Dotted key
	 */
	public static void Reset(string key) => toast_settings_reset(key);
	public static void ResetAll() => toast_settings_reset_all();

	/**
	 * @brief Writes every dirty group to disk
	 * @return False when the engine didn't finish within 2 seconds
	 */
	public static bool Save() => toast_settings_save() != 0;

	/**
	 * @brief Writes one group
	 * @param group  Group name, the first key segment
	 * @return False on timeout or a null name
	 */
	public static bool SaveGroup(string group) => toast_settings_save_group(group) != 0;

	public static void Restore() => toast_settings_restore();

	/**
	 * @brief Converts the project's config TOMLs into the binary form a packaged build reads
	 * @param configDir  Project config folder
	 * @param toastFile  Project `.toast` manifest
	 * @param stageDir   Packaging stage folder
	 * @return True on success; exceptions in the engine count as failure
	 */
	public static bool Cook(string configDir, string toastFile, string stageDir) =>
		toast_settings_cook(configDir, toastFile, stageDir) != 0;
	public static bool IsDirty => toast_settings_is_dirty() != 0;

	public static string ActivePath {
		get {
			var ptr = toast_settings_active_path();
			return ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
		}
	}

	/**
	 * @brief Engine export
	 * @return Number of registered settings; indices are only valid until a module loads or unloads
	 */
	[LibraryImport(EngineLib)]
	private static partial int toast_settings_count();

	/**
	 * @brief Engine export
	 * @param index  Setting index
	 * @param desc   Filled descriptor
	 * @return 0 for a bad index
	 */
	[LibraryImport(EngineLib)]
	private static partial int toast_settings_get_desc(int index, out ToastSettingDesc desc);

	/**
	 * @brief Engine export
	 * @param index   Setting index
	 * @param option  Option index
	 * @return UTF-8 label
	 */
	[LibraryImport(EngineLib)]
	private static partial IntPtr toast_settings_get_option(int index, int option);

	/**
	 * @brief Engine export
	 * @param index  Setting index
	 * @return UTF-8 asset type name
	 */
	[LibraryImport(EngineLib)]
	private static partial IntPtr toast_settings_get_asset_type(int index);

	/**
	 * @brief Engine export
	 * @param index  Setting index
	 * @return UTF-8 unit suffix
	 */
	[LibraryImport(EngineLib)]
	private static partial IntPtr toast_settings_get_unit(int index);

	/**
	 * @brief Engine export
	 * @param key  Dotted key
	 * @return Value as 0 or 1
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial int toast_settings_get_bool(string key);

	/**
	 * @brief Engine export
	 * @param key  Dotted key
	 * @return Value
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial long toast_settings_get_int(string key);

	/**
	 * @brief Engine export
	 * @param key  Dotted key
	 * @return Value
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial double toast_settings_get_float(string key);

	/**
	 * @brief Engine export
	 *
	 * Returns IntPtr rather than a marshalled string: the engine hands back a
	 * pointer it still owns, and letting the marshaller treat it as an owned
	 * string would have the runtime free the engine's buffer.
	 *
	 * @param key  Dotted key
	 * @return Engine-owned UTF-8 string
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial IntPtr toast_settings_get_string(string key);

	/**
	 * @brief Engine export
	 * @param key    Dotted key
	 * @param value  0 or 1
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_settings_set_bool(string key, int value);

	/**
	 * @brief Engine export
	 * @param key    Dotted key
	 * @param value  Value
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_settings_set_int(string key, long value);

	/**
	 * @brief Engine export
	 * @param key    Dotted key
	 * @param value  Value
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_settings_set_float(string key, double value);

	/**
	 * @brief Engine export
	 * @param key    Dotted key
	 * @param value  Value
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_settings_set_string(string key, string value);

	/**
	 * @brief Engine export
	 * @param key  Dotted key
	 * @return Engine-owned UTF-8 text
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial IntPtr toast_settings_get_text(string key);

	/**
	 * @brief Engine export
	 * @param key  Dotted key
	 * @return Engine-owned UTF-8 text
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial IntPtr toast_settings_get_default_text(string key);

	/**
	 * @brief Engine export
	 * @param key   Dotted key
	 * @param text  Value text
	 * @return 1 when accepted
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial int toast_settings_set_text(string key, string text);

	/**
	 * @brief Engine export
	 * @return Message of the last failed set, engine-owned
	 */
	[LibraryImport(EngineLib)]
	private static partial IntPtr toast_settings_last_error();

	/**
	 * @brief Engine export
	 * @param key  Dotted key
	 * @return 1 when overridden
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial int toast_settings_is_overridden(string key);

	/**
	 * @brief Engine export
	 * @param key  Dotted key
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial void toast_settings_reset(string key);

	[LibraryImport(EngineLib)]
	private static partial void toast_settings_reset_all();

	/**
	 * @brief Engine export
	 * @return 1 when the save was applied in time
	 */
	[LibraryImport(EngineLib)]
	private static partial int toast_settings_save();

	/**
	 * @brief Engine export
	 * @param group  Group name
	 * @return 1 when applied in time
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial int toast_settings_save_group(string group);

	[LibraryImport(EngineLib)]
	private static partial void toast_settings_restore();

	/**
	 * @brief Engine export
	 * @param configDir  Config folder
	 * @param toastFile  Manifest
	 * @param stageDir   Stage folder
	 * @return 1 on success
	 */
	[LibraryImport(EngineLib, StringMarshalling = StringMarshalling.Utf8)]
	private static partial int toast_settings_cook(string configDir, string toastFile, string stageDir);

	/**
	 * @brief Engine export
	 * @return 1 when any group is dirty
	 */
	[LibraryImport(EngineLib)]
	private static partial int toast_settings_is_dirty();

	/**
	 * @brief Engine export
	 * @return Engine-owned UTF-8 path
	 */
	[LibraryImport(EngineLib)]
	private static partial IntPtr toast_settings_active_path();
}

