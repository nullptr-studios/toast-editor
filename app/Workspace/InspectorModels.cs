/**
 * @file InspectorModels.cs
 * @author Xein
 * @date 25 Jun 2026
 * @brief Inspector data models: widget kinds, value formatting, and the field/group/card view models
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using editor.Components.Elements;
using editor.Engine;
using editor.Extensions;
using Proto.Events;

namespace editor.Workspace;

/**
 * @brief Which editor widget a field gets in the Inspector
 * @ingroup editor_workspace
 */
public enum WidgetKind {
	Float,
	Int,
	Enum,
	Bool,
	String,
	Vec2,
	Vec3,
	Vec4,
	AssetRef,
	NodeRef,
	ReadOnly,
	Color3,
	Color4,
	Array,
	Layers
}

/**
 * @brief Conversions between engine value strings and Inspector widgets
 *
 * The engine sends every value as text: numbers in invariant culture, vectors as space-separated
 * components, uids as 11-character strings, arrays as their elements joined by spaces.
 * @threadsafe
 * @ingroup editor_workspace
 */
public static class InspectorFormat {
	internal const string NullUid = "AAAAAAAAAAA";
	private static readonly Regex NumberToken = new(@"(?<!\w)-?\d+(\.\d+)?([eE][-+]?\d+)?", RegexOptions.Compiled);

	/**
	 * @brief Widget for a reflected C++ field
	 * @param fieldType Reflection field type ("float_t", "vec3_t", ...)
	 * @param isArray   Field is an array
	 * @param typeName  C++ type name; Handle<> uids become asset pickers, others node pickers
	 * @return Widget kind
	 */
	public static WidgetKind KindOf(string fieldType, bool isArray, string typeName) {
		if (isArray) return WidgetKind.Array;

		return fieldType switch {
			"bool_t" => WidgetKind.Bool,
			"int_t" => WidgetKind.Int,
			"float_t" => WidgetKind.Float,
			"double_t" => WidgetKind.Float,
			"string_t" => WidgetKind.String,
			"vec2_t" => WidgetKind.Vec2,
			"vec3_t" => WidgetKind.Vec3,
			"vec4_t" => WidgetKind.Vec4,
			"quaternion_t" => WidgetKind.Vec3, // shown as euler degrees; engine converts on the inspector path
			"uid_t" => typeName.Contains("Handle<") ? WidgetKind.AssetRef : WidgetKind.NodeRef,
			_ => WidgetKind.ReadOnly
		};
	}

	// matches scripting::LuaVarKind on the engine side
	/**
	 * @brief Widget for a Lua script variable
	 * @param kind    scripting::LuaVarKind value from the engine
	 * @param isArray Variable is an array
	 * @return Widget kind
	 */
	public static WidgetKind LuaKindOf(uint kind, bool isArray) {
		var baseKind = kind switch {
			0 => WidgetKind.Bool,
			1 => WidgetKind.Int,
			2 => WidgetKind.Float,
			3 => WidgetKind.String,
			4 => WidgetKind.Vec2,
			5 => WidgetKind.Vec3,
			6 => WidgetKind.Vec4,
			7 => WidgetKind.Color3,
			8 => WidgetKind.Color4,
			9 => WidgetKind.NodeRef,
			10 => WidgetKind.AssetRef,
			_ => WidgetKind.ReadOnly
		};
		return isArray ? WidgetKind.Array : baseKind;
	}

	// "toast::Node3D" -> "Node3D"
	/**
	 * @brief Strips the namespace
	 * @param typeName Type name
	 * @return Bare name
	 */
	public static string BareName(string typeName) {
		var i = typeName.LastIndexOf(':');
		return i >= 0 ? typeName[(i + 1)..] : typeName;
	}

	// "m_local_position" -> "Local Position"; "m_uid" -> "Uid"
	/**
	 * @brief Label for a field name: drops "m_" and title-cases the words
	 * @param rawName Field name
	 * @return Label
	 */
	public static string DisplayName(string rawName) {
		var name = rawName;
		if (name.StartsWith("m_", StringComparison.Ordinal)) name = name[2..];
		var words = name.Split('_', StringSplitOptions.RemoveEmptyEntries)
			.Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..]);
		return string.Join(' ', words);
	}

	/**
	 * @brief Label for a method name ("ResetVelocity" becomes "Reset Velocity")
	 * @param rawName Method name
	 * @return Label
	 */
	public static string MethodDisplayName(string rawName) {
		var separated = Regex.Replace(rawName, @"(?<=[a-z0-9])(?=[A-Z])", "_");
		return DisplayName(separated);
	}

	/**
	 * @brief Parses `Enum(...)` arguments, either "A, B, C" (values 0, 1, 2) or "A=1, B=4"
	 * @param args Attribute arguments
	 * @return Options, or null if mixed, duplicated or malformed
	 */
	public static EnumOption[]? ParseEnumOptions(string[] args) {
		if (args.Length == 0) return null;

		var explicitValues = args.All(a => a.Contains('='));
		if (!explicitValues && args.Any(a => a.Contains('='))) return null;

		var labels = new HashSet<string>(StringComparer.Ordinal);
		var values = new HashSet<int>();
		var result = new EnumOption[args.Length];
		for (var i = 0; i < args.Length; ++i) {
			var label = args[i].Trim();
			var value = i;
			if (explicitValues) {
				var separator = args[i].LastIndexOf('=');
				label = args[i][..separator].Trim();
				if (!int.TryParse(args[i][(separator + 1)..].Trim(), NumberStyles.Integer,
					    CultureInfo.InvariantCulture, out value))
					return null;
			}

			if (label.Length == 0 || !labels.Add(label) || !values.Add(value)) return null;
			result[i] = new EnumOption(label, value.ToString(CultureInfo.InvariantCulture));
		}

		return result;
	}

	/**
	 * @brief Formats a float so it round-trips
	 * @param v Value
	 * @return Text
	 */
	public static string Float(float v) {
		return v.ToString("R", CultureInfo.InvariantCulture);
	}

	/**
	 * @brief Parses a float in invariant culture
	 * @param s Text
	 * @param v Parsed value
	 * @return True on success
	 */
	public static bool TryFloat(string s, out float v) {
		return float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
	}

	/**
	 * @brief Parses an int in invariant culture
	 * @param s Text
	 * @param v Parsed value
	 * @return True on success
	 */
	public static bool TryInt(string s, out int v) {
		return int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
	}

	// layer masks are uint32
	// honestly i have no clue if ill receive them as -1 or 4294967295
	/**
	 * @brief Parses a layer mask sent as either a signed or unsigned 32-bit number
	 * @param s Text
	 * @param v Mask
	 * @return True on success
	 */
	public static bool TryMask(string s, out uint v) {
		v = 0;
		if (!long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wide) ||
		    wide < int.MinValue || wide > uint.MaxValue) return false;
		v = unchecked((uint)wide);
		return true;
	}

	/**
	 * @brief Parses every number in a vector string; brackets, commas and semicolons are ignored, bad tokens become 0
	 * @param s Text
	 * @return Components
	 */
	public static float[] Floats(string s) {
		var cleaned = s.Replace('[', ' ').Replace(']', ' ').Replace(',', ' ').Replace(';', ' ');
		return cleaned.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
			.Select(t => TryFloat(t, out var f) ? f : 0f)
			.ToArray();
	}

	// the inner T of Handle<T> or Box<T>, bare-named, used for picker/drag filtering
	/**
	 * @brief Inner type of Handle<T> or Box<T>, bare-named, used to filter pickers and drops
	 * @param typeName C++ type name
	 * @return Inner type, or null
	 */
	public static string? InnerType(string typeName) {
		var open = typeName.IndexOf('<');
		if (open < 0) return null;
		var depth = 1;
		for (var i = open + 1; i < typeName.Length; i++)
			if (typeName[i] == '<') {
				depth++;
			} else if (typeName[i] == '>') {
				depth--;
				if (depth == 0) {
					var inner = typeName.Substring(open + 1, i - open - 1).Trim();
					if (inner.Contains('<')) return InnerType(inner);
					var sep = inner.LastIndexOf(':');
					return sep >= 0 ? inner[(sep + 1)..] : inner;
				}
			}

		return null;
	}

	/**
	 * @brief Turns a C++ default-value expression into an engine value string, so the Inspector can tell if a field is at its default
	 * @param kind      Widget kind
	 * @param raw       Expression from reflection, e.g. "glm::vec3(1.0f)"
	 * @param fieldType Field type; quaternions get converted to Euler degrees
	 * @return Engine string, or null if it can't be worked out
	 */
	public static string? NormalizeDefault(WidgetKind kind, string? raw, string? fieldType = null) {
		if (string.IsNullOrWhiteSpace(raw)) return null;

		switch (kind) {
			case WidgetKind.Float:
			case WidgetKind.Int:
			case WidgetKind.Layers:
			case WidgetKind.Enum: {
				var m = NumberToken.Match(raw);
				return m.Success ? m.Value : null;
			}
			case WidgetKind.Bool:
				if (raw.Contains("true", StringComparison.OrdinalIgnoreCase)) return "true";
				if (raw.Contains("false", StringComparison.OrdinalIgnoreCase)) return "false";
				return null;
			case WidgetKind.String: {
				var q = raw.IndexOf('"');
				var q2 = raw.LastIndexOf('"');
				return q >= 0 && q2 > q ? raw.Substring(q + 1, q2 - q - 1) : null;
			}
			case WidgetKind.Vec2:
			case WidgetKind.Vec3:
			case WidgetKind.Color3:
			case WidgetKind.Vec4:
			case WidgetKind.Color4: {
				if (fieldType == "quaternion_t") return QuaternionDefaultToEuler(raw);
				var n = kind is WidgetKind.Vec2 ? 2 : kind is WidgetKind.Vec3 or WidgetKind.Color3 ? 3 : 4;
				var tokens = NumberToken.Matches(raw).Select(m => m.Value).ToList();
				if (tokens.Count == 0) return null;
				if (tokens.Count == 1) tokens = Enumerable.Repeat(tokens[0], n).ToList(); // glm::vecN(x) broadcasts
				if (tokens.Count < n) return null;
				return string.Join(' ', tokens.Take(n));
			}
			default:
				return null;
		}
	}

	/**
	 * @brief Converts a quaternion default to Euler degrees, handling both glm brace order (x,y,z,w) and constructor order (w,x,y,z)
	 * @param raw Expression
	 * @return "roll pitch yaw" in degrees, or null
	 */
	private static string? QuaternionDefaultToEuler(string raw) {
		var tokens = NumberToken.Matches(raw).Select(m => m.Value).ToList();
		if (tokens.Count == 0) return "0 0 0"; // {} → identity quaternion
		if (tokens.Count != 4) return null;
		if (!TryFloat(tokens[0], out var a) || !TryFloat(tokens[1], out var b) ||
		    !TryFloat(tokens[2], out var c) || !TryFloat(tokens[3], out var d)) return null;

		// glm brace-init uses struct member order x,y,z,w
		// glm constructor call uses mathematical order w,x,y,z
		// this is so retarded -x
		float x, y, z, w;
		if (raw.Contains('{')) {
			x = a;
			y = b;
			z = c;
			w = d;
		} else {
			w = a;
			x = b;
			y = c;
			z = d;
		}

		var roll = MathF.Atan2(2f * (w * x + y * z), 1f - 2f * (x * x + y * y));
		var pitch = MathF.Asin(Math.Clamp(2f * (w * y - z * x), -1f, 1f));
		var yaw = MathF.Atan2(2f * (w * z + x * y), 1f - 2f * (y * y + z * z));

		const float toDeg = 180f / MathF.PI;
		return $"{Float(roll * toDeg)} {Float(pitch * toDeg)} {Float(yaw * toDeg)}";
	}

	/**
	 * @brief Zero value used as the default when reflection has none
	 * @param kind Widget kind
	 * @return Engine string, or null
	 */
	public static string? TypeZero(WidgetKind kind) {
		return kind switch {
			WidgetKind.Float or WidgetKind.Int or WidgetKind.Layers => "0",
			WidgetKind.Bool => "false",
			WidgetKind.String => "",
			WidgetKind.Vec2 => "0 0",
			WidgetKind.Vec3 or WidgetKind.Color3 => "0 0 0",
			WidgetKind.Vec4 or WidgetKind.Color4 => "0 0 0 0",
			WidgetKind.Array => "",
			_ => null
		};
	}

	/**
	 * @brief Number of space-separated tokens per array element
	 * @param elementKind Element widget kind
	 * @return Tokens per element
	 */
	public static int ArrayElementStride(WidgetKind elementKind) {
		return elementKind switch {
			WidgetKind.Float or WidgetKind.Int or WidgetKind.Bool or WidgetKind.String
				or WidgetKind.AssetRef or WidgetKind.NodeRef => 1,
			WidgetKind.Vec2 => 2,
			WidgetKind.Vec3 or WidgetKind.Color3 => 3,
			WidgetKind.Vec4 or WidgetKind.Color4 => 4,
			_ => 1
		};
	}

	/**
	 * @brief Compares two engine strings; numbers and vectors within 0.0001
	 * @param kind Widget kind
	 * @param a    First value
	 * @param b    Second value
	 * @return True if equal
	 */
	public static bool ValuesEqual(WidgetKind kind, string a, string b) {
		switch (kind) {
			case WidgetKind.Float:
			case WidgetKind.Int:
			case WidgetKind.Vec2:
			case WidgetKind.Vec3:
			case WidgetKind.Color3:
			case WidgetKind.Vec4:
			case WidgetKind.Color4: {
				var fa = Floats(a);
				var fb = Floats(b);
				if (fa.Length != fb.Length) return false;
				return !fa.Where((t, i) => Math.Abs(t - fb[i]) > 1e-4f).Any();
			}
			case WidgetKind.Array:
				return string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal);
			case WidgetKind.Layers:
				return TryMask(a, out var ma) && TryMask(b, out var mb) ? ma == mb : string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal);
			default:
				return string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal);
		}
	}
}

// EnumOption(Label, Value) is one dropdown entry: shown label and engine value. Doxygen's C# parser
// can't read positional records, so it's kept out of the docs.
public sealed record EnumOption(string Label, string Value);

/**
 * @brief One editable field in the Inspector (a reflected C++ field, a Lua variable, or an array element)
 *
 * Holds the value in typed properties (Float, Int, X/Y/Z/W, Ref, ...) for the widgets to bind to, and
 * converts to and from the engine's string form. Values from the engine go through
 * ApplyEngineString() and don't raise Edited; user changes raise Edited with the new engine string.
 *
 * Attributes it reads: `Name`, `Unit`, `ReadOnly`/`InspectorNoModify`, `Range(min, max)`,
 * `Slider(min, max)`, `Enum(...)`, `Options`, `Color`, `Layers(partner)`, `LayersExcluded`, `Hidden`
 * (handled by the Inspector). A reset arrow shows when the value isn't the default; click it to reset.
 * @mainthread
 * @ingroup editor_workspace
 */
public partial class FieldVM : ObservableObject {
	private InspectorPasteCommand? m_appendArrayPasteCommand;
	private IInspectorClipboardHost? m_clipboardHost;
	private readonly string? m_default; // engine-encoded, null if unknown
	private readonly Dictionary<string, string> m_enumLabelToValue = new(StringComparer.Ordinal);
	private readonly Dictionary<string, string> m_enumValueToLabel = new(StringComparer.Ordinal);
	private InspectorPasteCommand? m_pasteArrayItemCommand;
	private InspectorPasteCommand? m_pasteCommand;
	[ObservableProperty] private bool m_bool;
	[ObservableProperty] private string? m_enumValue;

	[ObservableProperty] private float m_float;
	[ObservableProperty] private int m_int;
	[ObservableProperty] private uint m_mask;
	[ObservableProperty] private int m_layerRows = 2;
	[ObservableProperty] private FieldVM? m_layersPartner;
	private FieldVM? m_layersOwner;

	[ObservableProperty] private bool m_isDefault = true;
	[ObservableProperty] private string m_readOnlyText = "";
	[ObservableProperty] private string? m_ref;
	[ObservableProperty] private string? m_string = "";
	private bool m_suppress; // true while applying an engine value
	[ObservableProperty] private bool m_visible = true;
	[ObservableProperty] private float m_w;
	[ObservableProperty] private float m_x;
	[ObservableProperty] private float m_y;
	[ObservableProperty] private float m_z;

	/**
	 * @brief Builds a field from C++ reflection, reading its attributes and default
	 * @param info Reflected field
	 */
	public FieldVM(FieldInfo info) {
		ParameterName = info.Name;
		m_attributes = info.Attributes;
		Kind = InspectorFormat.KindOf(info.FieldType, info.IsArray, info.TypeName);
		if (!info.IsArray && ReflectionDatabase.HasAttr(info.Attributes, "Enum") &&
		    InspectorFormat.ParseEnumOptions(ReflectionDatabase.GetAttrArgs(info.Attributes, "Enum")) is
			    { } enumOptions) {
			Kind = WidgetKind.Enum;
			foreach (var option in enumOptions) {
				EnumOptions.Add(option.Label);
				m_enumLabelToValue[option.Label] = option.Value;
				m_enumValueToLabel[option.Value] = option.Label;
			}
		}

		if (!info.IsArray && info.FieldType == "string_t" && ReflectionDatabase.HasAttr(info.Attributes, "Options")) {
			Kind = WidgetKind.Enum;
			HasDynamicOptions = true;
		}

		var isColor = ReflectionDatabase.HasAttr(info.Attributes, "Color");
		if (isColor && !info.IsArray) {
			if (info.FieldType == "vec3_t") Kind = WidgetKind.Color3;
			else if (info.FieldType == "vec4_t") Kind = WidgetKind.Color4;
		}

		if (!info.IsArray && info.FieldType == "int_t") {
			if (ReflectionDatabase.HasAttr(info.Attributes, "Layers")) {
				Kind = WidgetKind.Layers;
				LayersPartnerName = ReflectionDatabase.GetAttr(info.Attributes, "Layers");
			} else if (ReflectionDatabase.HasAttr(info.Attributes, "LayersExcluded")) {
				Kind = WidgetKind.Layers;
				IsLayersPartner = true;
			}
		}

		var nameOverride = ReflectionDatabase.GetAttr(info.Attributes, "Name");
		DisplayName = string.IsNullOrEmpty(nameOverride) ? InspectorFormat.DisplayName(info.Name) : nameOverride;

		ReadOnly = ReflectionDatabase.HasAttr(info.Attributes, "ReadOnly")
			|| ReflectionDatabase.HasAttr(info.Attributes, "InspectorNoModify");

		Unit = ReflectionDatabase.GetAttr(info.Attributes, "Unit");
		RefType = InspectorFormat.InnerType(info.TypeName);

		// Slider(min, max) bounds the number like Range and draws it as a bar
		var slider = ReflectionDatabase.GetAttrArgs(info.Attributes, "Slider");
		var range = slider.Length >= 2 ? slider : ReflectionDatabase.GetAttrArgs(info.Attributes, "Range");
		Min = range.Length > 0 && InspectorFormat.TryFloat(range[0], out var lo) ? lo : double.NegativeInfinity;
		Max = range.Length > 1 && InspectorFormat.TryFloat(range[1], out var hi) ? hi : double.PositiveInfinity;
		IsSlider = slider.Length >= 2 && Kind is WidgetKind.Float or WidgetKind.Int && Max > Min;

		m_default = Kind == WidgetKind.Enum
			? EnumDefault(info.Default)
			: InspectorFormat.NormalizeDefault(Kind, info.Default, info.FieldType) ?? InspectorFormat.TypeZero(Kind);

		Segments.Add(new TextSegment(DisplayName, false));

		if (m_default != null) ApplyEngineString(m_default);

		if (Kind == WidgetKind.Array) {
			ArrayElementKind = isColor && info.FieldType == "vec3_t" ? WidgetKind.Color3
				: isColor && info.FieldType == "vec4_t" ? WidgetKind.Color4
				: InspectorFormat.KindOf(info.FieldType, false, info.TypeName);
			ArrayItems.CollectionChanged += (_, _) => OnUserEdited();
		}
	}

	/**
	 * @brief Builds a field from a Lua script variable
	 * @param info Script variable from the engine
	 */
	public FieldVM(LuaField info) {
		ParameterName = info.Path;
		IsLua = true;
		Kind = InspectorFormat.LuaKindOf(info.Kind, info.IsArray);
		if (Kind == WidgetKind.String && info.EnumOptions.Count > 0) {
			Kind = WidgetKind.Enum;
			foreach (var option in info.EnumOptions) {
				EnumOptions.Add(option);
				m_enumLabelToValue[option] = option;
				m_enumValueToLabel[option] = option;
			}
		}

		DisplayName = string.IsNullOrEmpty(info.DisplayName)
			? InspectorFormat.DisplayName(info.Name)
			: info.DisplayName;
		ReadOnly = info.ReadOnly;
		Unit = string.IsNullOrEmpty(info.Unit) ? null : info.Unit;
		RefType = string.IsNullOrEmpty(info.RefType) ? null : InspectorFormat.BareName(info.RefType);
		RefSchema = string.IsNullOrEmpty(info.RefSchema) ? null : info.RefSchema;
		Min = info.Min;
		Max = info.Max;
		// `---@range min max` is the Lua spelling of Slider(min, max): both ends set means a bar
		IsSlider = Kind is WidgetKind.Float or WidgetKind.Int && double.IsFinite(Min) && double.IsFinite(Max) && Max > Min;
		m_default = string.IsNullOrEmpty(info.DefaultValue) ? null : info.DefaultValue;

		Segments.Add(new TextSegment(DisplayName, false));

		if (Kind == WidgetKind.Array) {
			ArrayElementKind = InspectorFormat.LuaKindOf(info.Kind, false);
			ArrayItems.CollectionChanged += (_, _) => OnUserEdited();
		}

		ApplyEngineString(info.Value);
	}

	/**
	 * @brief Builds an array element
	 * @param elementKind Element widget
	 * @param displayName Label (empty for elements)
	 * @param readOnly    Not editable
	 * @param unit        Unit suffix
	 * @param refType     Picker filter type
	 * @param min         Minimum
	 * @param max         Maximum
	 * @param refSchema   Schema uid a data slot's picker filters by
	 */
	internal FieldVM(
		WidgetKind elementKind, string displayName, bool readOnly, string? unit, string? refType, double min,
		double max, string? refSchema = null) {
		ParameterName = "";
		Kind = elementKind;
		DisplayName = displayName;
		ReadOnly = readOnly;
		Unit = unit;
		RefType = refType;
		RefSchema = refSchema;
		Min = min;
		Max = max;
		m_default = InspectorFormat.TypeZero(elementKind);
		Segments.Add(new TextSegment(DisplayName, false));
		if (m_default != null) ApplyEngineString(m_default);
	}

	public string ParameterName { get; }
	public string DisplayName { get; }
	public WidgetKind Kind { get; }
	public bool IsLua { get; }
	public bool ReadOnly { get; }
	public double Min { get; }
	public double Max { get; }
	public bool IsSlider { get; }
	public string? Unit { get; }
	public string? RefType { get; }
	public string? RefSchema { get; }

	public DateTime LastEdit { get; private set; } = DateTime.MinValue;

	public bool ShowReset => Editable && !(IsDefault && (LayersPartner?.IsDefault ?? true));

	public ObservableCollection<TextSegment> Segments { get; } = [];

	public WidgetKind ArrayElementKind { get; }
	public bool IsArray => Kind == WidgetKind.Array;
	public ObservableCollection<FieldVM> ArrayItems { get; } = [];

	public bool IsFloat => Kind == WidgetKind.Float && !IsSlider;
	public bool IsInt => Kind == WidgetKind.Int && !IsSlider;
	public bool IsFloatSlider => Kind == WidgetKind.Float && IsSlider;
	public bool IsIntSlider => Kind == WidgetKind.Int && IsSlider;
	public bool IsEnum => Kind == WidgetKind.Enum;
	public bool IsBool => Kind == WidgetKind.Bool;
	public bool IsString => Kind == WidgetKind.String;
	public bool IsVec2 => Kind == WidgetKind.Vec2;
	public bool IsVec3 => Kind == WidgetKind.Vec3;
	public bool IsVec4 => Kind == WidgetKind.Vec4;
	public bool IsAssetRef => Kind == WidgetKind.AssetRef;
	public bool IsNodeRef => Kind == WidgetKind.NodeRef;
	public bool IsReadOnlyText => Kind == WidgetKind.ReadOnly;
	public bool IsLayers => Kind == WidgetKind.Layers;
	public bool IsVectorLayout => Kind is WidgetKind.Vec2 or WidgetKind.Vec3 or WidgetKind.Vec4 or WidgetKind.Layers;
	public string? LayersPartnerName { get; }
	public bool IsLayersPartner { get; }

	public event Action<FieldVM, LayerMasks>? LayersEdited;

	internal string? DefaultEngineValue => m_default;

	public bool Editable => !ReadOnly && Kind != WidgetKind.ReadOnly && !Locked;

	private JsonElement m_attributes;
	private string m_nodeUid = "";

	public string NodeUid {
		get => ParentArray?.NodeUid ?? m_nodeUid;
		internal set => m_nodeUid = value;
	}

	public FieldVM? ParentArray { get; private set; }

	public bool Locked => NodeUid.Length > 0 && EditorExtensionManager.Instance.IsFieldLocked(this);

	public bool ArrayEnabled => !ReadOnly && Kind != WidgetKind.ReadOnly;

	internal void RefreshLock() {
		OnPropertyChanged(nameof(Locked));
		OnPropertyChanged(nameof(Editable));
		OnPropertyChanged(nameof(ShowReset));
	}

	/**
	 * @brief Whether the C++ field was declared with a reflection attribute
	 * @param name Attribute name
	 * @return False for Lua variables
	 */
	internal bool HasAttribute(string name) => ReflectionDatabase.HasAttr(m_attributes, name);

	public bool IsColor3 => Kind == WidgetKind.Color3;
	public bool IsColor4 => Kind == WidgetKind.Color4;
	public bool IsVectorOrColor => Kind is WidgetKind.Vec2 or WidgetKind.Vec3 or WidgetKind.Vec4
		or WidgetKind.Color3 or WidgetKind.Color4;
	public int ComponentCount => Kind switch {
		WidgetKind.Vec2 => 2,
		WidgetKind.Vec3 or WidgetKind.Color3 => 3,
		WidgetKind.Vec4 or WidgetKind.Color4 => 4,
		_ => 0
	};
	public ObservableCollection<string> EnumOptions { get; } = [];

	public bool HasDynamicOptions { get; }

	/**
	 * @brief Replaces dynamic dropdown options sent by the engine
	 * @param options New options
	 */
	public void ApplyEngineOptions(IReadOnlyList<string> options) {
		if (!HasDynamicOptions || EnumOptions.SequenceEqual(options, StringComparer.Ordinal)) return;
		EnumOptions.Clear();
		m_enumLabelToValue.Clear();
		m_enumValueToLabel.Clear();
		foreach (var option in options) {
			EnumOptions.Add(option);
			m_enumLabelToValue[option] = option;
			m_enumValueToLabel[option] = option;
		}
	}
	internal string EngineValue => ToEngineString();
	public IAsyncCanExecuteCommand PasteCommand => m_pasteCommand ??= new InspectorPasteCommand(
		component => m_clipboardHost?.PasteFieldAsync(this, ClipboardComponent(component)) ?? Task.CompletedTask,
		component => m_clipboardHost?.CanPasteFieldAsync(this, ClipboardComponent(component)) ?? Task.FromResult(false));
	public IAsyncCanExecuteCommand PasteArrayItemCommand => m_pasteArrayItemCommand ??= new InspectorPasteCommand(
		item => m_clipboardHost?.PasteArrayItemAsync(this, item) ?? Task.CompletedTask,
		item => m_clipboardHost?.CanPasteArrayItemAsync(this, item) ?? Task.FromResult(false));
	public IAsyncCanExecuteCommand AppendArrayPasteCommand => m_appendArrayPasteCommand ??= new InspectorPasteCommand(
		_ => m_clipboardHost?.AppendArrayPasteAsync(this) ?? Task.CompletedTask,
		_ => m_clipboardHost?.CanAppendArrayPasteAsync(this) ?? Task.FromResult(false));

	public event Action<FieldVM, string>? Edited;

	/**
	 * @brief Updates the reset arrow here and on the owning layers field
	 * @param value New state
	 */
	partial void OnIsDefaultChanged(bool value) {
		OnPropertyChanged(nameof(ShowReset));
		m_layersOwner?.OnPropertyChanged(nameof(ShowReset));
	}

	/**
	 * @brief Links the partner back to this field
	 * @param oldValue Previous partner
	 * @param newValue New partner
	 */
	partial void OnLayersPartnerChanged(FieldVM? oldValue, FieldVM? newValue) {
		if (oldValue != null) oldValue.m_layersOwner = null;
		if (newValue != null) newValue.m_layersOwner = this;
		OnPropertyChanged(nameof(ShowReset));
	}

	/**
	 * @brief Mask edited
	 * @param value New mask
	 */
	partial void OnMaskChanged(uint value) {
		OnUserEdited();
	}

	/**
	 * @brief Layer grid edit: raises LayersEdited with both masks
	 * @param masks Included and excluded masks
	 */
	[RelayCommand]
	private void SetLayers(LayerMasks masks) {
		if (!Editable) return;
		LayersEdited?.Invoke(this, masks);
	}

	/**
	 * @brief Value edited
	 * @param value New value
	 */
	partial void OnFloatChanged(float value) {
		OnUserEdited();
	}

	/**
	 * @brief Value edited
	 * @param value New value
	 */
	partial void OnIntChanged(int value) {
		OnUserEdited();
	}

	/**
	 * @brief Value edited
	 * @param value New label
	 */
	partial void OnEnumValueChanged(string? value) {
		OnUserEdited();
	}

	/**
	 * @brief Value edited
	 * @param value New value
	 */
	partial void OnBoolChanged(bool value) {
		OnUserEdited();
	}

	/**
	 * @brief Value edited
	 * @param value New text
	 */
	partial void OnStringChanged(string? value) {
		OnUserEdited();
	}

	/**
	 * @brief Component edited
	 * @param value New value
	 */
	partial void OnXChanged(float value) {
		OnUserEdited();
	}

	/**
	 * @brief Component edited
	 * @param value New value
	 */
	partial void OnYChanged(float value) {
		OnUserEdited();
	}

	/**
	 * @brief Component edited
	 * @param value New value
	 */
	partial void OnZChanged(float value) {
		OnUserEdited();
	}

	/**
	 * @brief Component edited
	 * @param value New value
	 */
	partial void OnWChanged(float value) {
		OnUserEdited();
	}

	/**
	 * @brief Picker changed
	 * @param value New uid
	 */
	partial void OnRefChanged(string? value) {
		OnUserEdited();
	}

	/**
	 * @brief Appends one element per dropped asset that fits this array, as one edit
	 * @param assets Dropped assets, in drag order
	 * @return How many were added; zero for a non-asset array, a read-only one or no fitting assets
	 */
	public int AppendDroppedAssets(IEnumerable<AssetDragRef> assets) {
		if (!IsArray || !Editable || ArrayElementKind != WidgetKind.AssetRef) return 0;
		var added = 0;
		foreach (var asset in assets) {
			if (!AssetBox.Accepts(RefType, asset.Type)) continue;
			var child = CreateArrayElement();
			child.Ref = asset.Uid;
			WireChild(child);
			ArrayItems.Add(child);
			added++;
		}
		if (added > 0) OnUserEdited();
		return added;
	}

	[RelayCommand]
	private void AddArrayItem() {
		var child = CreateArrayElement();
		WireChild(child);
		ArrayItems.Add(child);
		OnUserEdited();
	}

	/**
	 * @brief Hooks an element so its edits re-send the whole array
	 * @param child Element
	 */
	private void WireChild(FieldVM child) {
		child.ParentArray = this;
		child.AttachClipboardHost(m_clipboardHost);
		child.Edited += (_, _) => OnUserEdited();
	}

	/**
	 * @brief Creates an unwired element of this array's type
	 * @return Element
	 */
	internal FieldVM CreateArrayElement() {
		var child = new FieldVM(ArrayElementKind, "", ReadOnly, Unit, RefType, Min, Max, RefSchema);
		child.AttachClipboardHost(m_clipboardHost);
		return child;
	}

	/**
	 * @brief Sets the copy/paste handler, for elements too
	 * @param host Inspector, or null
	 */
	internal void AttachClipboardHost(IInspectorClipboardHost? host) {
		m_clipboardHost = host;
		foreach (var child in ArrayItems) child.AttachClipboardHost(host);
	}

	/**
	 * @brief Reads one component
	 * @param index 0..3 for X..W
	 * @return Value, 0 if out of range
	 */
	internal float Component(int index) {
		return index switch {
			0 => X,
			1 => Y,
			2 => Z,
			3 => W,
			_ => 0
		};
	}

	/**
	 * @brief All components
	 * @return ComponentCount values
	 */
	internal float[] Components() {
		return Enumerable.Range(0, ComponentCount).Select(Component).ToArray();
	}

	/**
	 * @brief Clamps a pasted component to the field's range (colors at least 0, alpha 0..1)
	 * @param component Component index
	 * @param value     Value
	 * @return Clamped value
	 */
	internal float ClampComponent(int component, float value) {
		if (Kind == WidgetKind.Color4 && component == 3) return Math.Clamp(value, 0f, 1f);
		var min = Kind is WidgetKind.Color3 or WidgetKind.Color4
			? Math.Max(0f, double.IsNegativeInfinity(Min) ? 0f : (float)Min)
			: double.IsNegativeInfinity(Min) ? float.MinValue : (float)Min;
		var max = double.IsPositiveInfinity(Max) ? float.MaxValue : (float)Max;
		return min <= max ? Math.Clamp(value, min, max) : value;
	}

	/**
	 * @brief Joins element values into an array string, quoting strings
	 * @param values Element engine strings
	 * @return Array string
	 */
	internal string JoinArrayValues(IEnumerable<string> values) {
		return ArrayElementKind == WidgetKind.String
			? string.Join(' ', values.Select(EscapeArrayString))
			: string.Join(' ', values);
	}

	/**
	 * @brief Quotes a string element, escaping quotes and backslashes
	 * @param value Text
	 * @return Quoted text
	 */
	private static string EscapeArrayString(string value) {
		return $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
	}

	/**
	 * @brief Splits a string array: quoted items with \\ and \" escapes, or bare words
	 * @param text   Array string
	 * @param values Items
	 * @return False on an unclosed quote or junk after a closing quote
	 */
	private static bool TryParseStringArray(string text, out List<string> values) {
		values = [];
		for (var i = 0; i < text.Length;) {
			while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
			if (i == text.Length) return true;

			if (text[i] != '\"') {
				var start = i;
				while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
				values.Add(text[start..i]);
				continue;
			}

			i++;
			var value = new StringBuilder();
			var closed = false;
			while (i < text.Length) {
				if (text[i] == '\\' && i + 1 < text.Length && (text[i + 1] == '\"' || text[i + 1] == '\\')) {
					value.Append(text[i + 1]);
					i += 2;
				} else if (text[i] == '\"') {
					i++;
					closed = true;
					break;
				} else {
					value.Append(text[i++]);
				}
			}
			if (!closed || (i < text.Length && !char.IsWhiteSpace(text[i]))) return false;
			values.Add(value.ToString());
		}
		return true;
	}

	/**
	 * @brief Engine value for a dropdown label
	 * @param label Label
	 * @param value Engine value
	 * @return True if known
	 */
	internal bool TryEnumEngineValue(string label, out string value) {
		return m_enumLabelToValue.TryGetValue(label, out value!);
	}

	/**
	 * @brief Applies a pasted value and sends it, as if the user typed it
	 * @param value Engine string
	 * @return False if it was already equal
	 */
	internal bool ApplyPastedEngineString(string value) {
		var current = ToEngineString();
		if (InspectorFormat.ValuesEqual(Kind, current, value)) return false;
		ApplyEngineString(value);
		LastEdit = DateTime.UtcNow;
		Edited?.Invoke(this, value);
		return true;
	}

	/**
	 * @brief Copy item of the field context menu
	 * @param component Component index (int or string), or null for the whole value
	 * @return Completes after copying
	 */
	[RelayCommand]
	private Task Copy(object? component) {
		return m_clipboardHost?.CopyFieldAsync(this, ClipboardComponent(component)) ?? Task.CompletedTask;
	}

	/**
	 * @brief Copy item of an array element's menu
	 * @param item Element
	 * @return Completes after copying
	 */
	[RelayCommand]
	private Task CopyArrayItem(object? item) {
		return m_clipboardHost?.CopyArrayItemAsync(this, item) ?? Task.CompletedTask;
	}

	/**
	 * @brief Reads a component index from a command parameter
	 * @param value Int, numeric string, or anything else
	 * @return Index, or null
	 */
	private static int? ClipboardComponent(object? value) {
		return value switch {
			int component => component,
			string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture,
				out var component) => component,
			_ => null
		};
	}

	private void OnUserEdited() {
		if (m_suppress) return;
		LastEdit = DateTime.UtcNow;
		var s = ToEngineString();
		UpdateIsDefault(s);
		Edited?.Invoke(this, s);
	}

	/**
	 * @brief Current value in the engine's string form
	 * @return Engine string
	 */
	private string ToEngineString() {
		return Kind switch {
			WidgetKind.Float => InspectorFormat.Float(Float),
			WidgetKind.Int => Int.ToString(CultureInfo.InvariantCulture),
			// the prefab keeps the mask as an int
			WidgetKind.Layers => unchecked((int)Mask).ToString(CultureInfo.InvariantCulture),
			WidgetKind.Enum => EnumValue is not null && m_enumLabelToValue.TryGetValue(EnumValue, out var enumValue)
				? enumValue
				: EnumValue ?? "",
			WidgetKind.Bool => Bool ? "true" : "false",
			WidgetKind.String => String ?? "",
			WidgetKind.Vec2 => $"{InspectorFormat.Float(X)} {InspectorFormat.Float(Y)}",
			WidgetKind.Vec3 or WidgetKind.Color3 =>
				$"{InspectorFormat.Float(X)} {InspectorFormat.Float(Y)} {InspectorFormat.Float(Z)}",
			WidgetKind.Vec4 or WidgetKind.Color4 =>
				$"{InspectorFormat.Float(X)} {InspectorFormat.Float(Y)} {InspectorFormat.Float(Z)} {InspectorFormat.Float(W)}",
			WidgetKind.AssetRef or WidgetKind.NodeRef => Ref ?? InspectorFormat.NullUid,
			WidgetKind.Array => JoinArrayValues(ArrayItems.Select(c => c.ToEngineString())),
			_ => ReadOnlyText
		};
	}

	/**
	 * @brief Sets the value from an engine string without raising Edited
	 *
	 * Arrays reuse their element view models when the count is unchanged (keeps focus while the engine
	 * streams), and rebuild them otherwise.
	 * @param s Engine string
	 */
	public void ApplyEngineString(string s) {
		m_suppress = true;
		try {
			switch (Kind) {
				case WidgetKind.Float:
					if (InspectorFormat.TryFloat(s, out var f)) Float = f;
					break;
				case WidgetKind.Int:
					if (InspectorFormat.TryInt(s, out var i)) Int = i;
					break;
				case WidgetKind.Layers:
					if (InspectorFormat.TryMask(s, out var mask)) Mask = mask;
					break;
				case WidgetKind.Enum: {
					var value = s.Trim();
					EnumValue = m_enumValueToLabel.GetValueOrDefault(value, value);
					break;
				}
				case WidgetKind.Bool:
					Bool = s.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
					break;
				case WidgetKind.String:
					String = s;
					break;
				case WidgetKind.Vec2: {
					var p = InspectorFormat.Floats(s);
					if (p.Length >= 2) {
						X = p[0];
						Y = p[1];
					}

					break;
				}
				case WidgetKind.Vec3:
				case WidgetKind.Color3: {
					var p = InspectorFormat.Floats(s);
					if (p.Length >= 3) {
						X = p[0];
						Y = p[1];
						Z = p[2];
					}

					break;
				}
				case WidgetKind.Vec4:
				case WidgetKind.Color4: {
					var p = InspectorFormat.Floats(s);
					if (p.Length >= 4) {
						X = p[0];
						Y = p[1];
						Z = p[2];
						W = p[3];
					}

					break;
				}
				case WidgetKind.AssetRef:
				case WidgetKind.NodeRef:
					Ref = string.IsNullOrEmpty(s) || s == InspectorFormat.NullUid ? null : s;
					break;
				case WidgetKind.Array: {
					if (string.IsNullOrEmpty(s)) {
						ArrayItems.Clear();
						break;
					}

					if (string.Equals(s, ToEngineString(), StringComparison.Ordinal)) break;

					string[] tokens;
					if (ArrayElementKind == WidgetKind.String) {
						if (!TryParseStringArray(s, out var strings)) break;
						tokens = strings.ToArray();
					} else {
						tokens = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
					}
					var stride = InspectorFormat.ArrayElementStride(ArrayElementKind);
					var elementCount = tokens.Length / stride;

					string ElementAt(int idx) {
						return string.Join(' ', tokens.Skip(idx * stride).Take(stride));
					}

					if (elementCount == ArrayItems.Count) {
						for (var idx = 0; idx < elementCount; idx++) ArrayItems[idx].ApplyEngineString(ElementAt(idx));

						break;
					}

					ArrayItems.Clear();
					for (var idx = 0; idx < elementCount; idx++) {
						var child = new FieldVM(ArrayElementKind, "", ReadOnly, Unit, RefType, Min, Max, RefSchema);
						child.ApplyEngineString(ElementAt(idx));
						WireChild(child);
						ArrayItems.Add(child);
					}

					break;
				}
				default:
					ReadOnlyText = s;
					break;
			}
		} finally {
			m_suppress = false;
		}

		UpdateIsDefault(s);
	}

	/**
	 * @brief Works out an enum default from a C++ expression: a known numeric value, or the enumerator name matched loosely
	 * @param raw Expression, e.g. "Mode::FirstPerson"
	 * @return Engine value, or null
	 */
	private string? EnumDefault(string? raw) {
		if (string.IsNullOrWhiteSpace(raw)) return null;
		if (InspectorFormat.NormalizeDefault(WidgetKind.Int, raw) is { } numeric &&
		    m_enumValueToLabel.ContainsKey(numeric))
			return numeric;

		var separator = raw.LastIndexOf(':');
		var identifier = (separator >= 0 ? raw[(separator + 1)..] : raw).Trim().Trim('{', '}');
		var normalized = NormalizeEnumName(identifier);
		foreach (var option in m_enumLabelToValue)
			if (NormalizeEnumName(option.Key) == normalized)
				return option.Value;
		return null;
	}

	/**
	 * @brief Upper-cases and drops spaces and underscores for loose name matching
	 * @param value Name
	 * @return Normalized name
	 */
	private static string NormalizeEnumName(string value) {
		return value.Replace(" ", "").Replace("_", "").ToUpperInvariant();
	}

	/**
	 * @brief Recomputes IsDefault
	 * @param current Current engine string
	 */
	private void UpdateIsDefault(string current) {
		IsDefault = m_default is null || InspectorFormat.ValuesEqual(Kind, current, m_default);
	}

	[RelayCommand]
	private void Reset() {
		if (m_default is null) return;
		if (Kind == WidgetKind.Layers && LayersPartner is { } partner) {
			InspectorFormat.TryMask(m_default, out var included);
			InspectorFormat.TryMask(partner.m_default ?? "0", out var excluded);
			LayersEdited?.Invoke(this, new LayerMasks(included, excluded));
			return;
		}

		Edited?.Invoke(this, m_default);
		ApplyEngineString(m_default);
	}

	/**
	 * @brief Fuzzy-matches the label and highlights the matching letters
	 * @param query Filter text
	 * @return True if visible
	 */
	public bool ApplyFilter(string query) {
		Segments.Clear();
		if (string.IsNullOrEmpty(query)) {
			Segments.Add(new TextSegment(DisplayName, false));
			Visible = true;
			return true;
		}

		var matched = FuzzyMatcher.Segments(DisplayName, query);
		Segments.Add(new TextSegment(DisplayName, false));
		if (matched is not null) {
			Segments.Clear();
			foreach (var segment in matched) Segments.Add(segment);
		}

		Visible = matched is not null;
		return Visible;
	}
}

/**
 * @brief A card button for a `Button` method
 * @ingroup editor_workspace
 */
public partial class ButtonVM : ObservableObject {
	private readonly Action<string> m_invoke;

	/**
	 * @brief Creates a button
	 * @param label    Button text
	 * @param function Method or editor action name
	 * @param invoke   Click handler
	 */
	public ButtonVM(string label, string function, Action<string> invoke) {
		Label = label;
		Function = function;
		m_invoke = invoke;
	}

	public string Label { get; }
	public string Function { get; }

	[RelayCommand]
	private void Click() {
		m_invoke(Function);
	}
}

/**
 * @brief A subgroup inside a group (starts folded)
 * @ingroup editor_workspace
 */
public partial class SubgroupVM : ObservableObject, IInspectorClipboardScope {
	private readonly IInspectorClipboardHost m_clipboardHost;
	private readonly string m_key;
	private readonly bool m_ready;
	private readonly InspectorState m_state;
	private InspectorPasteCommand? m_pasteScopeCommand;

	[ObservableProperty] private bool m_collapsed;
	[ObservableProperty] private bool m_visible = true;

	/**
	 * @brief Creates a subgroup with its saved fold state
	 * @param name          Title
	 * @param key           Fold/clipboard key
	 * @param state         Fold state store
	 * @param clipboardHost Copy/paste handler
	 */
	internal SubgroupVM(string name, string key, InspectorState state, IInspectorClipboardHost clipboardHost) {
		Name = name;
		m_key = key;
		m_state = state;
		m_clipboardHost = clipboardHost;
		Collapsed = state.Get(key, true);
		m_ready = true;
	}

	public string Name { get; }
	public ObservableCollection<FieldVM> Fields { get; } = [];
	public IAsyncCanExecuteCommand PasteScopeCommand => m_pasteScopeCommand ??= new InspectorPasteCommand(
		_ => m_clipboardHost.PasteScopeAsync(this),
		_ => m_clipboardHost.CanPasteScopeAsync(this));
	InspectorClipboardScope IInspectorClipboardScope.ClipboardScope => InspectorClipboardScope.Subgroup;
	string IInspectorClipboardScope.ScopeKey => m_key;
	string IInspectorClipboardScope.ScopeName => Name;
	IEnumerable<FieldVM> IInspectorClipboardScope.ClipboardFields => Fields;

	public bool Expanded {
		get => !Collapsed;
		set => Collapsed = !value;
	}

	/**
	 * @brief Saves the fold state
	 * @param value New state
	 */
	partial void OnCollapsedChanged(bool value) {
		OnPropertyChanged(nameof(Expanded));
		if (m_ready) m_state.Set(m_key, value);
	}

	/**
	 * @brief Copy item of the context menu
	 * @return Completes after copying
	 */
	[RelayCommand]
	private Task CopyScope() {
		return m_clipboardHost.CopyScopeAsync(this);
	}

	/**
	 * @brief Filters the fields
	 * @param query Filter text
	 * @return True if any field matches
	 */
	public bool ApplyFilter(string query) {
		var any = false;
		foreach (var f in Fields) any |= f.ApplyFilter(query);
		Visible = any;
		return any;
	}
}

/**
 * @brief A colored group on a class card (starts folded)
 * @ingroup editor_workspace
 */
public partial class GroupVM : ObservableObject, IInspectorClipboardScope {
	private readonly IInspectorClipboardHost m_clipboardHost;
	private readonly string m_key;
	private readonly bool m_ready;
	private readonly InspectorState m_state;
	private InspectorPasteCommand? m_pasteScopeCommand;

	[ObservableProperty] private bool m_collapsed;
	[ObservableProperty] private bool m_visible = true;

	/**
	 * @brief Creates a group with its saved fold state
	 * @param name          Title
	 * @param colorKey      Accent color
	 * @param key           Fold/clipboard key
	 * @param state         Fold state store
	 * @param clipboardHost Copy/paste handler
	 */
	internal GroupVM(string name, string colorKey, string key, InspectorState state,
		IInspectorClipboardHost clipboardHost) {
		Name = name;
		ColorKey = colorKey;
		m_key = key;
		m_state = state;
		m_clipboardHost = clipboardHost;
		Collapsed = state.Get(key, true);
		m_ready = true;
	}

	public string Name { get; }
	public string ColorKey { get; }
	public ObservableCollection<FieldVM> Fields { get; } = [];
	public ObservableCollection<SubgroupVM> Subgroups { get; } = [];
	public IAsyncCanExecuteCommand PasteScopeCommand => m_pasteScopeCommand ??= new InspectorPasteCommand(
		_ => m_clipboardHost.PasteScopeAsync(this),
		_ => m_clipboardHost.CanPasteScopeAsync(this));
	InspectorClipboardScope IInspectorClipboardScope.ClipboardScope => InspectorClipboardScope.Group;
	string IInspectorClipboardScope.ScopeKey => m_key;
	string IInspectorClipboardScope.ScopeName => Name;
	IEnumerable<FieldVM> IInspectorClipboardScope.ClipboardFields =>
		Fields.Concat(Subgroups.SelectMany(s => ((IInspectorClipboardScope)s).ClipboardFields));

	public bool Expanded {
		get => !Collapsed;
		set => Collapsed = !value;
	}

	/**
	 * @brief Saves the fold state
	 * @param value New state
	 */
	partial void OnCollapsedChanged(bool value) {
		OnPropertyChanged(nameof(Expanded));
		if (m_ready) m_state.Set(m_key, value);
	}

	/**
	 * @brief Copy item of the context menu
	 * @return Completes after copying
	 */
	[RelayCommand]
	private Task CopyScope() {
		return m_clipboardHost.CopyScopeAsync(this);
	}

	/**
	 * @brief Filters fields and subgroups
	 * @param query Filter text
	 * @return True if anything matches
	 */
	public bool ApplyFilter(string query) {
		var any = false;
		foreach (var f in Fields) any |= f.ApplyFilter(query);
		foreach (var s in Subgroups) any |= s.ApplyFilter(query);
		Visible = any;
		return any;
	}
}

/**
 * @brief One card in the Inspector: a class of the node, a Lua script, or a profile section (starts open)
 * @ingroup editor_workspace
 */
public partial class ClassCardVM : ObservableObject, IInspectorClipboardScope {
	private readonly IInspectorClipboardHost m_clipboardHost;
	private readonly string m_key;
	private readonly bool m_ready;
	private readonly InspectorState m_state;
	private InspectorPasteCommand? m_pasteScopeCommand;

	[ObservableProperty] private bool m_expanded = true;
	[ObservableProperty] private bool m_visible = true;

	public bool IsPlain { get; init; }

	/**
	 * @brief Creates a card with its icon and saved fold state
	 * @param typeName      Title (class name or script name)
	 * @param colorKey      Accent color
	 * @param iconName      Node icon name; falls back to Circle
	 * @param key           Fold/clipboard key
	 * @param state         Fold state store
	 * @param clipboardHost Copy/paste handler
	 */
	internal ClassCardVM(string typeName, string colorKey, string iconName, string key, InspectorState state,
		IInspectorClipboardHost clipboardHost) {
		TypeName = typeName;
		ColorKey = colorKey;
		try {
			SmallIcon = new Bitmap(AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/1x/{iconName}.png")));
			LargeIcon = new Bitmap(AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/1.5x/{iconName}.png")));
		} catch (Exception ex) {
			Log.Warn($"Failed to load icon for {typeName} ({iconName}): {ex.Message}");
			SmallIcon = new Bitmap(AssetLoader.Open(new Uri("avares://editor/Resources/node_icons/1x/Circle.png")));
			LargeIcon = new Bitmap(AssetLoader.Open(new Uri("avares://editor/Resources/node_icons/1.5x/Circle.png")));
		}

		m_key = key;
		m_state = state;
		m_clipboardHost = clipboardHost;
		Expanded = !state.Get(key, false); // class cards default expanded
		m_ready = true;
	}

	public string TypeName { get; }
	public string ColorKey { get; }
	public Bitmap? SmallIcon { get; }
	public Bitmap? LargeIcon { get; }
	public ObservableCollection<FieldVM> Fields { get; } = [];
	public ObservableCollection<GroupVM> Groups { get; } = [];
	public ObservableCollection<ButtonVM> Buttons { get; } = [];
	public bool HasFields => Fields.Any();
	public bool HasGroups => Groups.Any();
	public bool HasButtons => Buttons.Any();
	public IAsyncCanExecuteCommand PasteScopeCommand => m_pasteScopeCommand ??= new InspectorPasteCommand(
		_ => m_clipboardHost.PasteScopeAsync(this),
		_ => m_clipboardHost.CanPasteScopeAsync(this));
	InspectorClipboardScope IInspectorClipboardScope.ClipboardScope => InspectorClipboardScope.Class;
	string IInspectorClipboardScope.ScopeKey => m_key;
	string IInspectorClipboardScope.ScopeName => TypeName;
	IEnumerable<FieldVM> IInspectorClipboardScope.ClipboardFields => Fields.Concat(Groups.SelectMany(g =>
		((IInspectorClipboardScope)g).ClipboardFields));

	/**
	 * @brief Saves the fold state
	 * @param value New state
	 */
	partial void OnExpandedChanged(bool value) {
		if (m_ready) m_state.Set(m_key, !value);
	}

	/**
	 * @brief Copy item of the card context menu
	 * @return Completes after copying
	 */
	[RelayCommand]
	private Task CopyScope() {
		return m_clipboardHost.CopyScopeAsync(this);
	}

	/**
	 * @brief Filters fields and groups; hides the card if nothing matches
	 * @param query Filter text
	 */
	public void ApplyFilter(string query) {
		foreach (var f in Fields) f.ApplyFilter(query);
		foreach (var g in Groups) g.ApplyFilter(query);

		if (string.IsNullOrEmpty(query)) {
			Visible = true;
		} else {
			var hasVisibleContent = Fields.Any(f => f.Visible) || Groups.Any(g => g.Visible);
			Visible = hasVisibleContent;
		}
	}
}
