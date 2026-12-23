/**
 * @file InspectorClipboard.cs
 * @author Xein
 * @date 04 Sep 2026
 * @brief Copy and paste of inspector values: single fields, vector components, array items and whole sections
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Avalonia.Input;
using editor.Assets;
using editor.Assets.Types;
using editor.Components.Elements;
using editor.Components.Modals;
using editor.Engine;

namespace editor.Workspace;

/**
 * @brief What a clipboard payload holds
 * @ingroup editor_workspace
 */
public enum InspectorClipboardScope {
	Value,
	Array,
	Class,
	Group,
	Subgroup
}

// the payload types are positional records; doxygen's C# parser reads their parameter lists as
// functions and reports bogus warnings, so they're kept out of the docs. They're plain JSON data:
// see the comments on each.
/**
 * @brief One copied value, tagged with enough type info to check a paste target
 * @param Kind        Widget kind of the source field
 * @param EngineValue Value in the engine's text form, e.g. `"1 2 3"`
 * @param ElementKind Element kind for arrays
 * @param RefType     Asset or node type for references
 * @param EnumLabel   Enum label (pasted by label, not number)
 * @param EnumOptions Every label of the source enum; the target must have the same list
 * @param Elements    Array elements
 */
public sealed record InspectorClipboardValue(
	WidgetKind Kind,
	string EngineValue,
	WidgetKind? ElementKind = null,
	string? RefType = null,
	string? EnumLabel = null,
	string[]? EnumOptions = null,
	InspectorClipboardValue[]? Elements = null
);

/**
 * @brief One field of a section copy
 * @param ParameterName Field name; paste matches fields by it
 * @param Value         The value
 */
public sealed record InspectorClipboardField(string ParameterName, InspectorClipboardValue Value);

/**
 * @brief What goes on the clipboard, as JSON under the `toast.inspector.clipboard` format
 * @param Version Format version; anything but #CurrentVersion is ignored
 * @param Scope   What was copied
 * @param ScopeId Section key for Class/Group/Subgroup; paste only goes to a section with the same key
 * @param Value   The value for Value/Array scope
 * @param Fields  The fields for section scopes
 */
public sealed record InspectorClipboardPayload(
	int Version,
	InspectorClipboardScope Scope,
	string? ScopeId,
	InspectorClipboardValue? Value,
	InspectorClipboardField[]? Fields
) {
	public const int CurrentVersion = 1;
}

/**
 * @brief An inspector section that can be copied and pasted as a whole (class card, group, subgroup)
 * @ingroup editor_workspace
 */
internal interface IInspectorClipboardScope {
	InspectorClipboardScope ClipboardScope { get; }
	string ScopeKey { get; }
	string ScopeName { get; }
	IEnumerable<FieldVM> ClipboardFields { get; }
}

/**
 * @brief The copy/paste operations the inspector's context menus call; InspectorViewModel implements it
 * @ingroup editor_workspace
 */
internal interface IInspectorClipboardHost {
	/**
	 * @brief Copies a field, or one component of a vector/color
	 * @param field     Field
	 * @param component Component index, or null for the whole field
	 * @return Completes when written
	 */
	Task CopyFieldAsync(FieldVM field, int? component = null);

	/**
	 * @brief Pastes into a field or one component
	 * @param field     Field
	 * @param component Component index, or null
	 * @return Completes when applied
	 */
	Task PasteFieldAsync(FieldVM field, int? component = null);

	/**
	 * @brief Whether the clipboard holds something that fits
	 * @param field     Field
	 * @param component Component index, or null
	 * @return True if paste would work
	 */
	Task<bool> CanPasteFieldAsync(FieldVM field, int? component = null);

	/**
	 * @brief Copies one array element
	 * @param array Array field
	 * @param item  Element
	 * @return Completes when written
	 */
	Task CopyArrayItemAsync(FieldVM array, object? item);

	/**
	 * @brief Pastes over one array element
	 * @param array Array field
	 * @param item  Element
	 * @return Completes when applied
	 */
	Task PasteArrayItemAsync(FieldVM array, object? item);

	/**
	 * @brief Whether the clipboard fits that element
	 * @param array Array field
	 * @param item  Element
	 * @return True if paste would work
	 */
	Task<bool> CanPasteArrayItemAsync(FieldVM array, object? item);

	/**
	 * @brief Appends the clipboard (a value or a whole array) to the end of an array
	 * @param array Array field
	 * @return Completes when applied
	 */
	Task AppendArrayPasteAsync(FieldVM array);

	/**
	 * @brief Whether appending would work
	 * @param array Array field
	 * @return True if so
	 */
	Task<bool> CanAppendArrayPasteAsync(FieldVM array);

	/**
	 * @brief Copies every field of a section
	 * @param scope Section
	 * @return Completes when written
	 */
	Task CopyScopeAsync(IInspectorClipboardScope scope);

	/**
	 * @brief Pastes into a section, field by field, as one undo step
	 * @param scope Section
	 * @return Completes when applied
	 */
	Task PasteScopeAsync(IInspectorClipboardScope scope);

	/**
	 * @brief Whether the clipboard holds a copy of the same kind of section
	 * @param scope Section
	 * @return True if paste would work
	 */
	Task<bool> CanPasteScopeAsync(IInspectorClipboardScope scope);
}

/**
 * @brief An ICommand whose CanExecute depends on reading the clipboard, which is async
 *
 * The context menu calls RefreshCanExecuteAsync() when it opens; until the check returns the item is
 * disabled. Results are cached per parameter.
 * @param execute Paste action
 * @param refresh Availability check
 * @ingroup editor_workspace
 */
internal sealed class InspectorPasteCommand(
	Func<object?, Task> execute,
	Func<object?, Task<bool>> refresh) : IAsyncCanExecuteCommand {
	private static readonly object s_nullParameter = new();
	private readonly Dictionary<object, bool> m_canExecute = [];

	public event EventHandler? CanExecuteChanged;

	/**
	 * @brief Returns the cached result of the last check
	 * @param parameter Command parameter
	 * @return False until a check said yes
	 */
	public bool CanExecute(object? parameter) {
		return m_canExecute.GetValueOrDefault(Key(parameter));
	}

	/**
	 * @brief Runs the paste; errors are logged, not thrown
	 * @param parameter Command parameter
	 */
	public async void Execute(object? parameter) {
		if (!CanExecute(parameter)) return;
		try {
			await execute(parameter);
		} catch (Exception ex) {
			Log.Error($"Inspector paste failed: {ex.Message}");
		}
	}

	/**
	 * @brief Disables the command, runs the availability check, then enables it if the check passed
	 * @param parameter Command parameter
	 * @return Completes when the check is done
	 */
	public async Task RefreshCanExecuteAsync(object? parameter) {
		var key = Key(parameter);
		m_canExecute[key] = false;
		CanExecuteChanged?.Invoke(this, EventArgs.Empty);
		try {
			m_canExecute[key] = await refresh(parameter);
		} catch (Exception ex) {
			m_canExecute[key] = false;
			Log.Warn($"Inspector paste availability check failed: {ex.Message}");
		}
		CanExecuteChanged?.Invoke(this, EventArgs.Empty);
	}

	/**
	 * @brief Cache key for a parameter
	 * @param parameter Parameter
	 * @return The parameter, or a sentinel for null
	 */
	private static object Key(object? parameter) {
		return parameter ?? s_nullParameter;
	}
}

/**
 * @brief Reads and writes the inspector payload on the system clipboard
 *
 * Each copy writes two formats: the JSON payload under `toast.inspector.clipboard`, and plain text so
 * pasting into a text editor gives something readable. Reads only look at the JSON format.
 * @mainthread
 * @ingroup editor_workspace
 */
internal static class InspectorClipboardService {
	private const string FormatName = "toast.inspector.clipboard";
	private static readonly DataFormat<string>? s_format = CreateFormat();
	private static readonly JsonSerializerOptions s_jsonOptions = new() {
		Converters = { new JsonStringEnumConverter() }
	};

	/**
	 * @brief Puts a payload and its text form on the clipboard, failures are logged
	 * @param payload Payload
	 * @param text    Plain-text version
	 * @return Completes when written
	 */
	public static async Task WriteAsync(InspectorClipboardPayload payload, string text) {
		if (s_format is null || ModalService.FindActiveWindow()?.Clipboard is not { } clipboard) return;
		try {
			var item = new DataTransferItem();
			item.Set(s_format, JsonSerializer.Serialize(payload, s_jsonOptions));
			item.SetText(text);
			var transfer = new DataTransfer();
			transfer.Add(item);
			await clipboard.SetDataAsync(transfer);
		} catch (Exception ex) {
			Log.Warn($"Inspector clipboard copy failed: {ex.Message}");
		}
	}

	/**
	 * @brief Reads and validates the payload
	 * @return Payload, or null if there's none, it's malformed, or the version differs
	 */
	public static async Task<InspectorClipboardPayload?> ReadAsync() {
		if (s_format is null || ModalService.FindActiveWindow()?.Clipboard is not { } clipboard) return null;
		using var transfer = await clipboard.TryGetDataAsync();
		if (transfer is null) return null;

		foreach (var item in transfer.Items) {
			if (!item.Formats.Contains(s_format)) continue;
			if (await item.TryGetRawAsync(s_format) is not string json) continue;
			try {
				var payload = JsonSerializer.Deserialize<InspectorClipboardPayload>(json, s_jsonOptions);
				return payload is not null && IsValid(payload) ? payload : null;
			} catch (JsonException) {
				return null;
			}
		}

		return null;
	}

	private static DataFormat<string>? CreateFormat() {
		try {
			return DataFormat.CreateStringApplicationFormat(FormatName);
		} catch (Exception ex) {
			try {
				Log.Error($"Inspector clipboard format could not be registered: {ex.Message}");
			} catch {
				// logging can be unavailable at the start
			}
			return null;
		}
	}

	/**
	 * @brief Checks a deserialized payload, since JSON from the clipboard can be anything (nulls included)
	 * @param payload Payload
	 * @return True if usable
	 */
	private static bool IsValid(InspectorClipboardPayload payload) {
		if (payload.Version != InspectorClipboardPayload.CurrentVersion) return false;
		if (payload.Scope is InspectorClipboardScope.Value or InspectorClipboardScope.Array)
			return payload.Value is not null && ValidValue(payload.Value);
		if (string.IsNullOrEmpty(payload.ScopeId) || payload.Fields is null) return false;
		return payload.Fields.All(field => field is not null && field.ParameterName is not null &&
			field.Value is not null && ValidValue(field.Value));
	}

	/**
	 * @brief Checks one value, recursing into array elements
	 * @param value Value
	 * @return True if usable
	 */
	private static bool ValidValue(InspectorClipboardValue value) {
		if (value.EngineValue is null) return false;
		if (value.Kind != WidgetKind.Array) return true;
		return value.ElementKind is not null && value.Elements is not null &&
		       value.Elements.All(element => element is not null && ValidValue(element));
	}
}

/**
 * @brief Turns fields into clipboard values and clipboard values back into engine values for a target field
 *
 * Paste rules, roughly: float and int convert into each other (ints must be whole and in range); Vec3
 * and Color3 are interchangeable, as are Vec4 and Color4; enums paste by label and need the same option
 * list; references need a compatible type (a node of that type or a subtype, an asset of that type, a
 * material instance into a material slot). Every result is clamped to the target's min/max.
 * @ingroup editor_workspace
 */
internal static class InspectorClipboardConverter {
	/**
	 * @brief Captures a field's value (recursing into arrays)
	 * @param field Field
	 * @return Clipboard value
	 */
	public static InspectorClipboardValue Capture(FieldVM field) {
		if (!field.IsArray)
			return new InspectorClipboardValue(
				field.Kind,
				field.EngineValue,
				RefType: field.RefType,
				EnumLabel: field.IsEnum ? field.EnumValue : null,
				EnumOptions: field.IsEnum ? field.EnumOptions.ToArray() : null);

		return new InspectorClipboardValue(
			WidgetKind.Array,
			field.EngineValue,
			field.ArrayElementKind,
			field.RefType,
			Elements: field.ArrayItems.Select(Capture).ToArray());
	}

	/**
	 * @brief Captures one component of a vector or color as a float
	 * @param field     Field
	 * @param component Component index
	 * @return Clipboard value
	 */
	public static InspectorClipboardValue CaptureComponent(FieldVM field, int component) {
		return new InspectorClipboardValue(WidgetKind.Float,
			InspectorFormat.Float(field.Component(component)));
	}

	/**
	 * @brief Strict check: same kind, same ref type, same array element kind, same enum options
	 * @param target Target field
	 * @param source Clipboard value
	 * @return True if they match exactly
	 */
	public static bool SameShape(FieldVM target, InspectorClipboardValue source) {
		if (target.Kind != source.Kind) return false;
		if (!string.Equals(target.RefType, source.RefType, StringComparison.Ordinal)) return false;
		if (target.IsArray && target.ArrayElementKind != source.ElementKind) return false;
		if (target.IsEnum) {
			var options = source.EnumOptions ?? [];
			if (!target.EnumOptions.SequenceEqual(options, StringComparer.Ordinal)) return false;
		}

		return true;
	}

	/**
	 * @brief Converts a clipboard value for a target field, following the rules above
	 * @param target      Target field
	 * @param source      Clipboard value
	 * @param engineValue Receives the value to send to the engine
	 * @return False if it doesn't fit
	 */
	public static bool TryConvert(FieldVM target, InspectorClipboardValue source, out string engineValue) {
		engineValue = "";
		if (target.IsArray) return TryConvertArray(target, source, out engineValue);

		switch (target.Kind) {
			case WidgetKind.Float:
				return TryNumericFloat(target, source, out engineValue);
			case WidgetKind.Int:
				return TryNumericInt(target, source, out engineValue);
			case WidgetKind.Vec2:
			case WidgetKind.Vec3:
			case WidgetKind.Vec4:
			case WidgetKind.Color3:
			case WidgetKind.Color4:
				return TryVector(target, source, out engineValue);
			case WidgetKind.Enum:
				return source.Kind == WidgetKind.Enum && source.EnumLabel is { } label &&
				       target.TryEnumEngineValue(label, out engineValue);
			case WidgetKind.Bool:
				if (source.Kind != WidgetKind.Bool) return false;
				if (!bool.TryParse(source.EngineValue, out var boolean)) return false;
				engineValue = boolean ? "true" : "false";
				return true;
			case WidgetKind.String:
				if (source.Kind != WidgetKind.String) return false;
				engineValue = source.EngineValue;
				return true;
			case WidgetKind.AssetRef:
			case WidgetKind.NodeRef:
				if (source.Kind != target.Kind || !ReferenceCompatible(target, source)) return false;
				engineValue = string.IsNullOrEmpty(source.EngineValue)
					? InspectorFormat.NullUid
					: source.EngineValue;
				return true;
			default:
				return false;
		}
	}

	/**
	 * @brief Pastes a number into one component, keeping the others
	 * @param target      Vector or color field
	 * @param component   Component index
	 * @param source      Clipboard value (float or int)
	 * @param engineValue Receives the whole new vector
	 * @return False if it doesn't fit
	 */
	public static bool TryConvertComponent(
		FieldVM target, int component, InspectorClipboardValue source, out string engineValue) {
		engineValue = "";
		if (!target.IsVectorOrColor || component < 0 || component >= target.ComponentCount) return false;
		if (!TryNumeric(target, source, out var value)) return false;
		var converted = target.ClampComponent(component, (float)value);
		var components = target.Components();
		components[component] = converted;
		engineValue = string.Join(' ', components.Select(InspectorFormat.Float));
		return true;
	}

	/**
	 * @brief Appends a copied value, or every element of a copied array, to an array
	 *
	 * All or nothing: if any element doesn't convert, nothing is appended.
	 * @param array       Array field
	 * @param payload     Clipboard payload (Value or Array scope)
	 * @param engineValue Receives the whole new array
	 * @return False if it doesn't fit
	 */
	public static bool TryAppend(
		FieldVM array, InspectorClipboardPayload payload, out string engineValue) {
		engineValue = "";
		if (!array.IsArray) return false;

		var additions = payload.Scope switch {
			InspectorClipboardScope.Value when payload.Value is not null => [payload.Value],
			InspectorClipboardScope.Array when payload.Value?.Elements is not null &&
			                                   ArrayTypesCompatible(array, payload.Value) => payload.Value.Elements,
			_ => null
		};
		if (additions is null) return false;

		var values = array.ArrayItems.Select(i => i.EngineValue).ToList();
		foreach (var source in additions) {
			var target = array.CreateArrayElement();
			if (!TryConvert(target, source, out var converted)) return false;
			values.Add(converted);
		}

		engineValue = array.JoinArrayValues(values);
		return true;
	}

	/**
	 * @brief Replaces a whole array, converting each element; all or nothing
	 * @param target      Array field
	 * @param source      Copied array
	 * @param engineValue Receives the new array
	 * @return False if it doesn't fit
	 */
	private static bool TryConvertArray(FieldVM target, InspectorClipboardValue source, out string engineValue) {
		engineValue = "";
		if (source.Kind != WidgetKind.Array || source.Elements is null || !ArrayTypesCompatible(target, source))
			return false;
		var values = new List<string>(source.Elements.Length);
		foreach (var sourceElement in source.Elements) {
			var targetElement = target.CreateArrayElement();
			if (!TryConvert(targetElement, sourceElement, out var converted)) return false;
			values.Add(converted);
		}

		engineValue = target.JoinArrayValues(values);
		return true;
	}

	/**
	 * @brief Element-kind check for arrays: numbers mix, Vec3/Color3 and Vec4/Color4 mix, refs need the same type
	 * @param target Array field
	 * @param source Copied array
	 * @return True if compatible
	 */
	private static bool ArrayTypesCompatible(FieldVM target, InspectorClipboardValue source) {
		if (source.Kind != WidgetKind.Array || source.ElementKind is not { } sourceKind) return false;
		var targetKind = target.ArrayElementKind;
		if ((targetKind is WidgetKind.Float or WidgetKind.Int) &&
		    (sourceKind is WidgetKind.Float or WidgetKind.Int))
			return true;
		if (CompatibleVectorKinds(targetKind, sourceKind)) return true;
		if (targetKind != sourceKind) return false;
		if (targetKind is WidgetKind.AssetRef or WidgetKind.NodeRef)
			return string.Equals(target.RefType, source.RefType, StringComparison.Ordinal);
		return targetKind is not (WidgetKind.Array or WidgetKind.ReadOnly);
	}

	/**
	 * @brief Pastes a number into a float field, clamped
	 * @param target      Float field
	 * @param source      Clipboard value
	 * @param engineValue Receives the value
	 * @return False if not a number
	 */
	private static bool TryNumericFloat(FieldVM target, InspectorClipboardValue source, out string engineValue) {
		engineValue = "";
		if (!TryNumeric(target, source, out var value)) return false;
		engineValue = InspectorFormat.Float(target.ClampComponent(0, (float)value));
		return true;
	}

	/**
	 * @brief Pastes a number into an int field: must be whole and fit an int; then clamped to the field's range
	 * @param target      Int field
	 * @param source      Clipboard value
	 * @param engineValue Receives the value
	 * @return False if fractional, out of int range, or the field's range is empty
	 */
	private static bool TryNumericInt(FieldVM target, InspectorClipboardValue source, out string engineValue) {
		engineValue = "";
		if (!TryNumeric(target, source, out var value) || Math.Truncate(value) != value ||
		    value < int.MinValue || value > int.MaxValue)
			return false;
		var min = double.IsNegativeInfinity(target.Min) ? int.MinValue : Math.Ceiling(target.Min);
		var max = double.IsPositiveInfinity(target.Max) ? int.MaxValue : Math.Floor(target.Max);
		if (min > max) return false;
		var clamped = Math.Clamp((double)value, min, max);
		engineValue = ((int)clamped).ToString(CultureInfo.InvariantCulture);
		return true;
	}

	/**
	 * @brief Reads a float or int clipboard value as a double; rejects NaN and infinity
	 * @param target Unused; kept for symmetry with the other converters
	 * @param source Clipboard value
	 * @param value  Receives the number
	 * @return False if not numeric
	 */
	private static bool TryNumeric(FieldVM target, InspectorClipboardValue source, out double value) {
		value = 0;
		if (source.Kind == WidgetKind.Int) {
			if (!InspectorFormat.TryInt(source.EngineValue, out var integer)) return false;
			value = integer;
			return true;
		}
		if (source.Kind != WidgetKind.Float) return false;
		if (!InspectorFormat.TryFloat(source.EngineValue, out var floating) || !float.IsFinite(floating)) return false;
		value = floating;
		return true;
	}

	/**
	 * @brief Pastes a vector or color: accepts spaces, commas, semicolons and brackets as separators
	 * @param target      Vector or color field
	 * @param source      Clipboard value
	 * @param engineValue Receives the value, each component clamped
	 * @return False if kinds don't match or the component count differs
	 */
	private static bool TryVector(FieldVM target, InspectorClipboardValue source, out string engineValue) {
		engineValue = "";
		if (!CompatibleVectorKinds(target.Kind, source.Kind)) return false;
		var tokens = source.EngineValue.Replace('[', ' ').Replace(']', ' ').Replace(',', ' ').Replace(';', ' ')
			.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
		if (tokens.Length != target.ComponentCount) return false;
		var values = new float[tokens.Length];
		for (var i = 0; i < tokens.Length; i++)
			if (!InspectorFormat.TryFloat(tokens[i], out values[i]) || !float.IsFinite(values[i])) return false;
		for (var i = 0; i < values.Length; i++) values[i] = target.ClampComponent(i, values[i]);
		engineValue = string.Join(' ', values.Select(InspectorFormat.Float));
		return true;
	}

	/**
	 * @brief Vec2↔Vec2, Vec3/Color3 ↔ Vec3/Color3, Vec4/Color4 ↔ Vec4/Color4
	 * @param target Target kind
	 * @param source Source kind
	 * @return True if compatible
	 */
	private static bool CompatibleVectorKinds(WidgetKind target, WidgetKind source) {
		return (target, source) switch {
			(WidgetKind.Vec2, WidgetKind.Vec2) => true,
			(WidgetKind.Vec3 or WidgetKind.Color3, WidgetKind.Vec3 or WidgetKind.Color3) => true,
			(WidgetKind.Vec4 or WidgetKind.Color4, WidgetKind.Vec4 or WidgetKind.Color4) => true,
			_ => false
		};
	}

	/**
	 * @brief Checks a copied node or asset uid against the target slot's type
	 *
	 * A null uid always fits. For nodes, the live node's type is checked when it exists in the hierarchy,
	 * else the copied ref type must match. For assets, the asset database's type is checked (a material
	 * instance fits a material slot), else the copied ref type must match.
	 * @param target Reference field
	 * @param source Clipboard value
	 * @return True if the reference may be pasted
	 */
	private static bool ReferenceCompatible(FieldVM target, InspectorClipboardValue source) {
		var uid = source.EngineValue;
		if (string.IsNullOrEmpty(uid) || uid == InspectorFormat.NullUid) return true;
		if (target.Kind == WidgetKind.NodeRef) {
			if (string.IsNullOrEmpty(target.RefType)) return true;
			if (HierarchyViewModel.Current?.Find(uid) is { } node)
				return ReflectionDatabase.IsTypeOrSubtypeOf(node.Type, target.RefType);
			return string.Equals(target.RefType, source.RefType, StringComparison.Ordinal);
		}

		if (string.IsNullOrEmpty(target.RefType)) return true;
		if (AssetDatabase.TryResolve(uid, out _, out var assetType)) {
			var targetType = NormalizeAssetType(target.RefType);
			return string.Equals(targetType, assetType, StringComparison.OrdinalIgnoreCase) ||
			       string.Equals(targetType, "material", StringComparison.OrdinalIgnoreCase) &&
			       string.Equals(assetType, "material_instance", StringComparison.OrdinalIgnoreCase);
		}

		return string.Equals(target.RefType, source.RefType, StringComparison.Ordinal);
	}

	/**
	 * @brief Maps an asset type name or C++ type name to the registry's type id
	 * @param type Type text
	 * @return Registry type, or @p type unchanged
	 */
	private static string NormalizeAssetType(string type) {
		return AssetTypeRegistry.ByType(type)?.Type ?? AssetTypeRegistry.ByCppTypeName(type)?.Type ?? type;
	}
}
