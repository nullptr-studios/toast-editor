/**
 * @file GenericModels.cs
 * @author Xein
 * @brief Field model of the Data Editor, plus the schema descriptor records it's built from
 * @ingroup editor_editors
 * @date 28 Jun 2026
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using editor.Components.Elements;
using Tomlyn.Model;

namespace editor.Editors;

/**
 * @brief One editable value in a data asset: a scalar, vector, color, reference, object or array
 *
 * Everything lives on one class. TypeKey picks the kind ("bool", "int", "float", "string", "enum",
 * "node", "asset", "vec2", "vec3", "color3", "color4", "object", "array") and GenericView shows the
 * matching editor through the Is* flags. Values sit in typed slots (BoolVal, IntVal, FloatVal,
 * StringVal, RefUid, X..W); only the slot for the current TypeKey is read when saving, so changing
 * the type keeps the old slot's value around but ignores it.
 *
 * Objects and arrays hold Children. Array children have no name and NameEditable false; object
 * children have names. Every value change calls NotifyDirty, which the owner points at its own
 * IsDirty, and children forward theirs to the parent's.
 *
 * Row flags used by the shared row controls: ShouldSplitRow (IRowSplittable) splits the row into
 * name and value columns when the name is editable; RowVisible (IRowVisible) hides rows whose
 * variant isn't active or that a custom widget has claimed; IsStructRow (IStructRow) marks struct
 * array elements so ArrayBox can show their keys.
 *
 * @code
 * var hp = new GenericFieldVM { Name = "max_health", TypeKey = "int", IntVal = 100, NameEditable = false };
 * hp.Minimum = 0;
 * object toml = hp.ToTomlValue();                     // 100L
 * var back = GenericFieldVM.FromToml("max_health", toml); // TypeKey "int"
 * @endcode
 * @mainthread
 * @ingroup editor_editors
 */
public partial class GenericFieldVM : ObservableObject, IRowSplittable, IRowVisible, IStructRow {
	public static readonly IReadOnlyList<string> AllFieldTypes = [
		"bool", "int", "float", "string", "enum", "node", "asset",
		"vec2", "vec3", "color3", "color4", "object", "array"
	];

	// restrict to types expressible in plain TOML
	public static readonly IReadOnlyList<string> BasicFieldTypes = [
		"bool", "int", "float", "string", "object", "array"
	];

	[ObservableProperty] private string m_arrayElementType = "string";
	[ObservableProperty] private bool m_boolVal;
	[ObservableProperty] private bool m_childrenLocked;

	[ObservableProperty] private string m_displayName = "";

	private IReadOnlyList<string> m_enumAllowedValues = [];

	[ObservableProperty] private bool m_expanded = true;

	[ObservableProperty] private float m_floatVal;
	[ObservableProperty] private int m_intVal;
	[ObservableProperty] private double m_maximum = double.PositiveInfinity;

	[ObservableProperty] private double m_minimum = double.NegativeInfinity;

	[ObservableProperty] private string m_name = "";
	[ObservableProperty] private bool m_nameEditable = true;

	[ObservableProperty] private string m_refType = "";
	[ObservableProperty] private string m_refUid = "";
	[ObservableProperty] private string m_stringVal = "";
	[ObservableProperty] private string m_typeKey = "string";

	[ObservableProperty] private string m_unit = "";
	[ObservableProperty] private bool m_variantVisible = true;

	[ObservableProperty] private bool m_ownedByWidget;

	// x-toast-widget of this field
	[ObservableProperty] private string m_widget = "";

	[ObservableProperty] private float m_x, m_y/**< Y component. */, m_z/**< Z component. */, m_w/**< W component. */;

	public IReadOnlyList<string> FieldTypes { get; set; } = AllFieldTypes;

	public IReadOnlyList<string> Variants { get; set; } = [];

	public bool ChildrenEditable => !ChildrenLocked;

	public Func<GenericFieldVM>? ArrayItemFactory { get; set; }

	public IReadOnlyList<string> EnumAllowedValues {
		get => m_enumAllowedValues;
		set {
			m_enumAllowedValues = value;
			OnPropertyChanged();
			OnPropertyChanged(nameof(HasEnumOptions));
			OnPropertyChanged(nameof(IsEnumWithOptions));
			OnPropertyChanged(nameof(IsEnumWithoutOptions));
		}
	}

	public ObservableCollection<GenericFieldVM> Children { get; } = [];

	public Action? NotifyDirty { get; set; }
	public Action<GenericFieldVM>? RemoveCallback { get; set; }

	public bool IsFloat => TypeKey == "float";
	public bool IsInt => TypeKey == "int";
	public bool IsBool => TypeKey == "bool";
	public bool IsString => TypeKey == "string";
	public bool IsNode => TypeKey == "node";
	public bool IsAsset => TypeKey == "asset";
	public bool IsVec2 => TypeKey == "vec2";
	public bool IsVec3 => TypeKey == "vec3";
	public bool IsColor3 => TypeKey == "color3";
	public bool IsColor4 => TypeKey == "color4";
	public bool IsObject => TypeKey == "object";
	public bool IsArray => TypeKey == "array";
	public bool IsEnum => TypeKey == "enum";

	public bool IsVectorLayout => TypeKey is "vec2" or "vec3";
	public bool IsScalar => !IsVectorLayout && !IsObject && !IsArray;
	public bool IsScalarOrVec => !IsObject && !IsArray;

	public bool HasEnumOptions => m_enumAllowedValues.Count > 0;
	public bool IsEnumWithOptions => IsEnum && HasEnumOptions;
	public bool IsEnumWithoutOptions => IsEnum && !HasEnumOptions;

	public bool IsNamedScalar => IsScalar && !NameEditable && !string.IsNullOrEmpty(Name);
	public bool IsArrayItem => !NameEditable && string.IsNullOrEmpty(Name);
	public bool IsNamedField => !NameEditable && !string.IsNullOrEmpty(Name);
	public bool IsUnnamedScalar => IsScalar && !IsNamedScalar;

	public string DisplayLabel => string.IsNullOrEmpty(DisplayName) ? FormatFieldName(Name) : DisplayName;

	public bool ShouldSplitRow => NameEditable;

	public bool RowVisible => VariantVisible && !OwnedByWidget;

	public bool IsColorWheels => IsObject && Widget == "color_wheels";

	// IStructRow: true only for a struct (object) array element (no name, not editable, object type)
	public bool IsStructRow => IsArrayItem && IsObject;
	IList IStructRow.StructKeys => Children;

	/**
	 * @brief Updates RowVisible and marks dirty
	 * @param value  New value
	 */
	partial void OnVariantVisibleChanged(bool value) {
		OnPropertyChanged(nameof(RowVisible));
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Updates RowVisible
	 * @param value  New value
	 */
	partial void OnOwnedByWidgetChanged(bool value) {
		OnPropertyChanged(nameof(RowVisible));
	}

	/**
	 * @brief Updates IsColorWheels
	 * @param value  New value
	 */
	partial void OnWidgetChanged(string value) {
		OnPropertyChanged(nameof(IsColorWheels));
	}

	/**
	 * @brief Updates ChildrenEditable
	 * @param value  New value
	 */
	partial void OnChildrenLockedChanged(bool value) {
		OnPropertyChanged(nameof(ChildrenEditable));
	}

	/**
	 * @brief Raises every type flag and marks dirty
	 * @param value  New type
	 */
	partial void OnTypeKeyChanged(string value) {
		OnPropertyChanged(nameof(IsFloat));
		OnPropertyChanged(nameof(IsInt));
		OnPropertyChanged(nameof(IsBool));
		OnPropertyChanged(nameof(IsString));
		OnPropertyChanged(nameof(IsNode));
		OnPropertyChanged(nameof(IsAsset));
		OnPropertyChanged(nameof(IsVec2));
		OnPropertyChanged(nameof(IsVec3));
		OnPropertyChanged(nameof(IsColor3));
		OnPropertyChanged(nameof(IsColor4));
		OnPropertyChanged(nameof(IsObject));
		OnPropertyChanged(nameof(IsColorWheels));
		OnPropertyChanged(nameof(IsArray));
		OnPropertyChanged(nameof(IsEnum));
		OnPropertyChanged(nameof(IsVectorLayout));
		OnPropertyChanged(nameof(IsScalar));
		OnPropertyChanged(nameof(IsScalarOrVec));
		OnPropertyChanged(nameof(IsEnumWithOptions));
		OnPropertyChanged(nameof(IsEnumWithoutOptions));
		OnPropertyChanged(nameof(IsNamedScalar));
		OnPropertyChanged(nameof(IsUnnamedScalar));
		OnPropertyChanged(nameof(IsStructRow));
		NotifyDirty?.Invoke();
	}

	/**
	 * @param raw  snake_case key
	 * @return Words with capitals, "max_health" to "Max Health"
	 */
	public static string FormatFieldName(string raw) {
		if (string.IsNullOrEmpty(raw)) return raw;
		var words = raw.Split('_', StringSplitOptions.RemoveEmptyEntries)
			.Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..]);
		return string.Join(' ', words);
	}

	/**
	 * @brief Updates DisplayLabel
	 * @param value  New value
	 */
	partial void OnDisplayNameChanged(string value) {
		OnPropertyChanged(nameof(DisplayLabel));
	}

	/**
	 * @brief Raises the name flags and marks dirty
	 * @param value  New name
	 */
	partial void OnNameChanged(string value) {
		OnPropertyChanged(nameof(IsNamedScalar));
		OnPropertyChanged(nameof(IsArrayItem));
		OnPropertyChanged(nameof(IsNamedField));
		OnPropertyChanged(nameof(IsUnnamedScalar));
		OnPropertyChanged(nameof(IsStructRow));
		OnPropertyChanged(nameof(DisplayLabel));
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Raises the name flags
	 * @param value  New value
	 */
	partial void OnNameEditableChanged(bool value) {
		OnPropertyChanged(nameof(ShouldSplitRow));
		OnPropertyChanged(nameof(IsNamedScalar));
		OnPropertyChanged(nameof(IsArrayItem));
		OnPropertyChanged(nameof(IsNamedField));
		OnPropertyChanged(nameof(IsUnnamedScalar));
		OnPropertyChanged(nameof(IsStructRow));
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnFloatValChanged(float value) {
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnIntValChanged(int value) {
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnBoolValChanged(bool value) {
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnStringValChanged(string value) {
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnRefUidChanged(string value) {
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnXChanged(float value) {
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnYChanged(float value) {
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnZChanged(float value) {
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnWChanged(float value) {
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Retypes every child and marks dirty
	 * @param value  New element type
	 */
	partial void OnArrayElementTypeChanged(string value) {
		foreach (var child in Children) child.TypeKey = value;
		NotifyDirty?.Invoke();
	}

	[RelayCommand]
	private void RemoveThis() {
		RemoveCallback?.Invoke(this);
	}

	[RelayCommand]
	private void AddArrayItem() {
		var child = ArrayItemFactory?.Invoke()
			?? new GenericFieldVM { TypeKey = ArrayElementType, NameEditable = false };
		WireChild(child);
		Children.Add(child);
		NotifyDirty?.Invoke();
	}

	[RelayCommand]
	private void AddObjectChild() {
		var child = new GenericFieldVM { Name = "field", TypeKey = "string", NameEditable = true };
		WireChild(child);
		Children.Add(child);
		NotifyDirty?.Invoke();
	}

	/**
	 * @brief Gives a new child this field's type list and routes its dirty notifications here
	 * @param child  New child
	 */
	private void WireChild(GenericFieldVM child) {
		child.FieldTypes = FieldTypes;
		child.NotifyDirty = () => NotifyDirty?.Invoke();
		child.Children.CollectionChanged += (_, _) => NotifyDirty?.Invoke();
	}

	/**
	 * @brief Sets FieldTypes on this field and all descendants
	 * @param types  Type list
	 */
	public void SetFieldTypesRecursive(IReadOnlyList<string> types) {
		FieldTypes = types;
		foreach (var c in Children) c.SetFieldTypesRecursive(types);
	}

	/**
	 * @brief Builds a field (and its children) from a parsed TOML value
	 * @param name Key, or empty for an array item
	 * @param tomlValue Value from Tomlyn
	 * @param typeHint TypeKey to use; empty to guess from the value (see InferType())
	 * @return The field, values of the wrong shape for the hint are left at defaults
	 */
	public static GenericFieldVM FromToml(string name, object tomlValue, string typeHint = "") {
		var vm = new GenericFieldVM { Name = name };
		vm.TypeKey = string.IsNullOrEmpty(typeHint) ? InferType(tomlValue) : typeHint;

		// Fill the value slot for the type. Vectors read as many components as the array has; arrays
		// take their element type from the first element (inline arrays) or are object arrays
		// (arrays of tables); objects recurse, guessing each member's type.
		switch (vm.TypeKey) {
			case "float":
				vm.FloatVal = TomlToFloat(tomlValue);
				break;
			case "int":
				vm.IntVal = TomlToInt(tomlValue);
				break;
			case "bool":
				vm.BoolVal = tomlValue is bool b && b;
				break;
			case "string" or "enum":
				vm.StringVal = tomlValue?.ToString() ?? "";
				break;
			case "node" or "asset":
				vm.RefUid = tomlValue?.ToString() ?? "";
				break;
			case "vec2" when tomlValue is TomlArray a2:
				vm.X = TomlToFloat(a2.Count > 0 ? a2[0] : 0f);
				vm.Y = TomlToFloat(a2.Count > 1 ? a2[1] : 0f);
				break;
			case "vec3" or "color3" when tomlValue is TomlArray a3:
				vm.X = TomlToFloat(a3.Count > 0 ? a3[0] : 0f);
				vm.Y = TomlToFloat(a3.Count > 1 ? a3[1] : 0f);
				vm.Z = TomlToFloat(a3.Count > 2 ? a3[2] : 0f);
				break;
			case "color4" when tomlValue is TomlArray a4:
				vm.X = TomlToFloat(a4.Count > 0 ? a4[0] : 0f);
				vm.Y = TomlToFloat(a4.Count > 1 ? a4[1] : 0f);
				vm.Z = TomlToFloat(a4.Count > 2 ? a4[2] : 0f);
				vm.W = TomlToFloat(a4.Count > 3 ? a4[3] : 0f);
				break;
			// Items get no name and NameEditable false so they render as array rows.
			case "array" when tomlValue is TomlArray arr: {
				var elemType = InferArrayElementType(arr);
				vm.ArrayElementType = elemType;
				foreach (var elem in arr) {
					var child = FromToml("", elem!, elemType);
					child.NameEditable = false;
					vm.Children.Add(child);
				}

				break;
			}
			case "array" when tomlValue is TomlTableArray tableArr: {
				vm.ArrayElementType = "object";
				foreach (var elem in tableArr) {
					var child = FromToml("", elem, "object");
					child.NameEditable = false;
					vm.Children.Add(child);
				}

				break;
			}
			case "object" when tomlValue is TomlTable tbl:
				foreach (var (k, v) in tbl)
					vm.Children.Add(FromToml(k, v));
				break;
		}

		return vm;
	}

	public object ToTomlValue() {
		return TypeKey switch {
			"float" => FloatVal,
			"int" => (long)IntVal,
			"bool" => BoolVal,
			"string" or "enum" => StringVal,
			"node" or "asset" => RefUid,
			"vec2" => new TomlArray { X, Y },
			"vec3" or "color3" => new TomlArray { X, Y, Z },
			"color4" => new TomlArray { X, Y, Z, W },
			"array" => BuildChildArray(),
			"object" => BuildChildTable(),
			_ => StringVal
		};
	}

	private TomlArray BuildChildArray() {
		var arr = new TomlArray();
		foreach (var c in Children) arr.Add(c.ToTomlValue());
		return arr;
	}

	private TomlTable BuildChildTable() {
		var t = new TomlTable();
		foreach (var c in Children) {
			if (!c.VariantVisible) continue;
			t[c.Name] = c.ToTomlValue();
		}

		return t;
	}

	/**
	 * @param val  TOML value
	 * @return Best-guess TypeKey
	 */
	private static string InferType(object? val) {
		return val switch {
			bool => "bool",
			long or int => "int",
			double or float => "float",
			TomlArray arr => InferArrayType(arr),
			TomlTableArray => "array",
			TomlTable => "object",
			_ => "string"
		};
	}

	/**
	 * @brief Guesses vec2/vec3/color4 for all-number arrays of length 2/3/4; without a schema a 3-number array is always
	 * vec3, never color3
	 * @param arr  Array
	 * @return TypeKey
	 */
	private static string InferArrayType(TomlArray arr) {
		var allNumbers = arr.Count > 0 && arr.All(e => e is double or float or long or int);
		if (allNumbers)
			return arr.Count switch {
				2 => "vec2",
				3 => "vec3",
				4 => "color4",
				_ => "array"
			};
		return "array";
	}

	/**
	 * @param arr  Array
	 * @return Element TypeKey from the first element; "string" for empty arrays
	 */
	private static string InferArrayElementType(TomlArray arr) {
		if (arr.Count == 0) return "string";
		return arr[0] switch {
			bool => "bool",
			long => "int",
			double => "float",
			TomlTable => "object",
			_ => "string"
		};
	}

	/**
	 * @param v  TOML number
	 * @return As float, 0 if not a number
	 */
	private static float TomlToFloat(object? v) {
		return v switch {
			double d => (float)d,
			float f => f,
			long l => l,
			int i => i,
			_ => 0f
		};
	}

	/**
	 * @param v  TOML number
	 * @return As int (truncated), 0 if not a number
	 */
	private static int TomlToInt(object? v) {
		return v switch {
			long l => (int)l,
			int i => i,
			double d => (int)d,
			_ => 0
		};
	}
}

/**
 * @brief One property of a JSON schema, as GenericViewModel reads it
 *
 * Built by GenericViewModel.ParseProperties() from the property's `x-toast-*` keys.
 * @param Name Property key
 * @param TypeKey GenericFieldVM type, or a struct name from `definitions`; empty with a type switch
 * @param IsArray Declared as `type[]`
 * @param DefaultStr The `default` value as JSON text
 * @param Description The `description`
 * @param EnumOptions Values for an enum
 * @param MinValue `minimum` (or `exclusiveMinimum`)
 * @param MaxValue `maximum` (or `exclusiveMaximum`)
 * @param Variants `x-toast-variants`: discriminator values this property belongs to
 * @param RefType `x-toast-asset-type` or `x-toast-node-type`
 * @param TypeSwitch `x-toast-type-switch`, or null
 * @return The descriptor (doxygen reads positional records as functions)
 * @ingroup editor_editors
 */
public record SchemaFieldDescriptor(
	string Name,
	string TypeKey,
	bool IsArray,
	string DefaultStr,
	string Description,
	IReadOnlyList<string> EnumOptions,
	double? MinValue,
	double? MaxValue,
	IReadOnlyList<string> Variants,
	string RefType,
	TypeSwitchDescriptor? TypeSwitch
) {
	// Short forms for the common cases; the rest default to empty. Doxygen folds these into the
	// record entry above, so they carry plain comments.
	// Plain field. @param Name Key. @param TypeKey Type. @param IsArray Array of TypeKey. @param DefaultStr Default JSON. @param Description Help text.
	public SchemaFieldDescriptor(string Name, string TypeKey, bool IsArray, string DefaultStr, string Description)
		: this(Name, TypeKey, IsArray, DefaultStr, Description, [], null, null, [], "", null) { }

	// Enum field. @param Name Key. @param TypeKey Type. @param IsArray Array. @param DefaultStr Default JSON. @param Description Help text. @param EnumOptions Options.
	public SchemaFieldDescriptor(
		string Name, string TypeKey, bool IsArray, string DefaultStr, string Description,
		IReadOnlyList<string> EnumOptions)
		: this(Name, TypeKey, IsArray, DefaultStr, Description, EnumOptions, null, null, [], "", null) { }

	// Field with bounds. @param Name Key. @param TypeKey Type. @param IsArray Array. @param DefaultStr Default JSON. @param Description Help text. @param EnumOptions Options. @param MinValue Lower bound. @param MaxValue Upper bound.
	public SchemaFieldDescriptor(
		string Name, string TypeKey, bool IsArray, string DefaultStr, string Description,
		IReadOnlyList<string> EnumOptions, double? MinValue, double? MaxValue)
		: this(Name, TypeKey, IsArray, DefaultStr, Description, EnumOptions, MinValue, MaxValue, [], "", null) { }

	public string DisplayName { get; init; } = "";

	public string Unit { get; init; } = "";

	public string Widget { get; init; } = "";
}

/**
 * @brief The type a switched field takes for one controller value
 * @param TypeKey     Type to use
 * @param DefaultStr  Default as JSON text
 * @return The case (doxygen reads positional records as functions)
 * @ingroup editor_editors
 */
public record TypeSwitchCase(string TypeKey, string DefaultStr);

/**
 * @brief `x-toast-type-switch`: the field's type follows another field's value
 * @param Field  Name of the controlling root field (an enum)
 * @param Cases  Type per controller value
 * @return The descriptor (doxygen reads positional records as functions)
 * @ingroup editor_editors
 */
public record TypeSwitchDescriptor(string Field, IReadOnlyDictionary<string, TypeSwitchCase> Cases);

/**
 * @brief A struct from the schema's `definitions`
 * @param Discriminator  Enum member that selects variants, or empty
 * @param Fields         Members
 * @return The definition (doxygen reads positional records as functions)
 * @ingroup editor_editors
 */
public record StructDef(string Discriminator, List<SchemaFieldDescriptor> Fields);
