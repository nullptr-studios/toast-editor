/**
 * @file SchemaViewModel.cs
 * @author Xein
 * @brief The Schema Editor: edits a JSON schema that the Data Editor uses to lay out data assets
 * @ingroup editor_editors
 * @date 27 Jun 2026
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using editor.Assets;
using editor.Git;
using editor.Assets.Types;
using editor.Components.Modals;
using editor.Workspace;

namespace editor.Editors;

/**
 * @brief View model of the Schema Editor dock tool, which edits one `.schema.json` at a time
 *
 * Opening: SchemaAsset's EditorTool is "SchemaEditor"; MainWindowViewModel sends it to
 * DockFactory.OpenSchemaEditor(), which checks for unsaved changes and calls OpenFile(). One
 * instance exists, made by DockFactory with Id "SchemaEditor".
 *
 * The Properties tab lists root properties (Fields); the Types tab lists struct types
 * (StructTypes) that become `definitions`. The advanced view toggle and the selected tab are
 * remembered in SchemaEditorState. On save, SchemaSaved fires and MainWindowViewModel passes the
 * path to GenericViewModel.RefreshFromSchema(), so an open data file picks up the change at once.
 *
 * The file written is draft-07 JSON schema plus the `x-toast-*` keys GenericViewModel reads; see
 * BuildFieldNode() for the mapping.
 * @see GenericViewModel
 * @mainthread
 * @ingroup editor_editors
 */
public partial class SchemaViewModel : Tool, IAutosavable {
	[ObservableProperty] private string m_currentPath = "";
	[ObservableProperty] private string m_currentUid = "";
	[ObservableProperty] private string m_displayTitle = "Schema Editor";
	[ObservableProperty] private string m_fileName = "";
	[ObservableProperty] private bool m_isDirty;
	[ObservableProperty] private string m_rootDiscriminator = "";
	[ObservableProperty] private bool m_advancedView;

	private bool m_loading;
	private bool m_toolStateLoaded;
	private SchemaEditorState? m_toolState;
	[ObservableProperty] private bool m_showProperties = true;

	public SchemaViewModel() {
		Fields.CollectionChanged += (_, _) => {
			if (!m_loading) IsDirty = true;
			NotifyRootFieldOptionsChanged();
		};
		StructTypes.CollectionChanged += (_, _) => {
			if (!m_loading) {
				IsDirty = true;
				NotifyTypesChanged();
			}
		};

		if (Design.IsDesignMode) InitDesignData();
	}

	public bool ShowTypes => !ShowProperties;

	public ObservableCollection<SchemaFieldItemVM> Fields { get; } = [];
	public ObservableCollection<StructTypeVM> StructTypes { get; } = [];

	public IEnumerable<string> AllTypes => SchemaFieldItemVM.PrimitiveTypes.Concat(StructTypes.Select(s => s.Name));

	public IEnumerable<string> RootEnumFieldNames => Fields.Where(f => f.TypeKey == "enum").Select(f => f.Name);

	public IEnumerable<string> RootDiscriminatorOptions => new[] { "" }.Concat(RootEnumFieldNames);

	public bool HasContent => !string.IsNullOrEmpty(CurrentPath);

	public bool IsAutosaveDirty => IsDirty && HasContent;

	public string? AutosaveFileName => HasContent ? CurrentUid + AssetTypeRegistry.GetExtension(CurrentPath) : null;

	/**
	 * @brief IAutosavable: writes the current JSON
	 * @param virtualPath  Target
	 * @return Completes when written
	 */
	public Task WriteAutosaveAsync(string virtualPath) {
		return File.WriteAllTextAsync(ProjectContext.Resolve(virtualPath), SerializeDocument());
	}

	/**
	 * @brief Updates ShowTypes
	 * @param value  New value
	 */
	partial void OnShowPropertiesChanged(bool value) {
		OnPropertyChanged(nameof(ShowTypes));
	}

	public event Action<string>? SchemaSaved;

	private void InitDesignData() {
		m_loading = true;
		CurrentPath = "character.schema.json";

		SchemaFieldItemVM F(string name, string type) {
			return new SchemaFieldItemVM(this) { Name = name, TypeKey = type };
		}

		Fields.Add(F("health", "int"));
		Fields.Add(F("speed", "float"));
		Fields.Add(F("is_flying", "bool"));
		Fields.Add(F("display_name", "string"));
		Fields.Add(F("spawn_point", "vec2"));
		Fields.Add(F("velocity", "vec3"));
		Fields.Add(F("tint", "color3"));
		Fields.Add(F("glow", "color4"));
		Fields.Add(F("target", "node"));
		Fields.Add(F("icon", "asset"));

		var arrayField = F("tags", "string");
		arrayField.IsArray = true;
		Fields.Add(arrayField);

		var enumField = F("faction", "enum");
		enumField.EnumOptions.Add(new StringOptionVM { Value = "ally" });
		enumField.EnumOptions.Add(new StringOptionVM { Value = "enemy" });
		enumField.EnumOptions.Add(new StringOptionVM { Value = "neutral" });
		Fields.Add(enumField);

		var statsType = new StructTypeVM(this) { Name = "Stats" };
		statsType.Fields.Add(new SchemaFieldItemVM(this) { Name = "attack", TypeKey = "int" });
		statsType.Fields.Add(new SchemaFieldItemVM(this) { Name = "defense", TypeKey = "int" });
		statsType.Fields.Add(new SchemaFieldItemVM(this) { Name = "crit", TypeKey = "float" });
		StructTypes.Add(statsType);

		m_loading = false;
		IsDirty = false;
	}

	/**
	 * @param key  Type name
	 * @return True if a struct type has that name
	 */
	public bool IsStructType(string key) {
		return StructTypes.Any(s => s.Name == key);
	}

	/**
	 * @brief Updates FileName, HasContent and the title
	 * @param value  New path
	 */
	partial void OnCurrentPathChanged(string value) {
		FileName = Path.GetFileName(value);
		OnPropertyChanged(nameof(HasContent));
		UpdateTitle();
	}

	/**
	 * @brief Updates the title
	 * @param value  New value
	 */
	partial void OnIsDirtyChanged(bool value) {
		UpdateTitle();
	}

	/**
	 * @brief Marks dirty
	 * @param value  New value
	 */
	partial void OnRootDiscriminatorChanged(string value) {
		if (!m_loading) IsDirty = true;
	}

	/**
	 * @brief Tells every row and saves the setting
	 * @param value  New value
	 */
	partial void OnAdvancedViewChanged(bool value) {
		foreach (var f in Fields) f.NotifyAdvancedViewChanged();
		foreach (var st in StructTypes) {
			st.NotifyAdvancedViewChanged();
			foreach (var f in st.Fields) f.NotifyAdvancedViewChanged();
		}

		if (m_toolState is null) return;
		m_toolState.AdvancedView = value;
		m_toolState.Save();
	}

	private void UpdateTitle() {
		DisplayTitle = string.IsNullOrEmpty(FileName) ? "Schema Editor"
			: IsDirty ? $"{FileName} *"
			: FileName;
	}

	public void NotifyTypesChanged() {
		OnPropertyChanged(nameof(AllTypes));
		foreach (var f in Fields) f.NotifyAvailableTypesChanged();
		foreach (var st in StructTypes)
		foreach (var f in st.Fields)
			f.NotifyAvailableTypesChanged();
	}

	public void NotifyRootFieldOptionsChanged() {
		OnPropertyChanged(nameof(RootEnumFieldNames));
		OnPropertyChanged(nameof(RootDiscriminatorOptions));
		foreach (var f in Fields) f.NotifyTypeSwitchOptionsChanged();
		foreach (var st in StructTypes)
		foreach (var f in st.Fields)
			f.NotifyTypeSwitchOptionsChanged();
	}

	/**
	 * @brief Loads a schema, replacing what's open; bad JSON leaves it empty
	 * @param uid                    Schema uid
	 * @param virtualPath            Virtual path
	 * @param contentSourceRealPath  Read from this file instead (autosave recovery); starts dirty
	 */
	public void OpenFile(string uid, string virtualPath, string? contentSourceRealPath = null) {
		EnsureToolStateLoaded();

		m_loading = true;
		CurrentUid = uid;
		CurrentPath = virtualPath;
		Fields.Clear();
		StructTypes.Clear();
		RootDiscriminator = "";

		var realPath = contentSourceRealPath ?? ProjectContext.Resolve(CurrentPath);
		try {
			if (File.Exists(realPath)) LoadFromJson(File.ReadAllText(realPath));
		} catch { }

		IsDirty = contentSourceRealPath != null;
		m_loading = false;
	}

	private void EnsureToolStateLoaded() {
		if (m_toolStateLoaded) return;
		m_toolStateLoaded = true;
		m_toolState = SchemaEditorState.Load();
		AdvancedView = m_toolState.AdvancedView;
		ShowProperties = m_toolState.SelectedTab != "types";
	}

	/**
	 * @brief Fills StructTypes from `definitions` (first, so field types resolve) and Fields from `properties`
	 * @param text  Schema JSON
	 */
	private void LoadFromJson(string text) {
		var root = JsonNode.Parse(text)?.AsObject();
		if (root is null) return;

		if (root["definitions"] is JsonObject defs)
			foreach (var (typeName, typeNode) in defs) {
				var st = new StructTypeVM(this) { Name = typeName };
				if (typeNode?["properties"] is JsonObject stProps)
					LoadFieldsInto(stProps, st.Fields);
				st.Discriminator = typeNode?["x-toast-discriminator"]?.GetValue<string>() ?? "";
				StructTypes.Add(st);
			}

		if (root["properties"] is JsonObject props)
			LoadFieldsInto(props, Fields);

		RootDiscriminator = root["x-toast-discriminator"]?.GetValue<string>() ?? "";
	}

	/**
	 * @brief Reads each property's type, options, default, bounds and `x-toast-*` keys into rows
	 * @param props   A `properties` object
	 * @param target  Row list
	 */
	private void LoadFieldsInto(JsonObject props, ObservableCollection<SchemaFieldItemVM> target) {
		foreach (var (key, val) in props) {
			var field = new SchemaFieldItemVM(this) { Name = key };

			// Type: `x-toast-type` (with [] for arrays), else the plain JSON type. Plain JSON arrays without
			// x-toast-type come back as "string"; this editor always writes x-toast-type, so only
			// hand-written schemas hit that.
			var xType = val?["x-toast-type"]?.GetValue<string>() ?? "";
			if (xType.EndsWith("[]")) {
				field.IsArray = true;
				field.TypeKey = xType[..^2];
			} else if (!string.IsNullOrEmpty(xType)) {
				field.TypeKey = xType;
			} else {
				field.TypeKey = val?["type"]?.GetValue<string>() switch {
					"boolean" => "bool",
					"integer" => "int",
					"number" => "float",
					_ => "string"
				};
			}

			if (field.TypeKey == "enum" && val?["enum"] is JsonArray enumArr)
				foreach (var opt in enumArr)
					if (opt?.GetValue<string>() is { } s)
						field.EnumOptions.Add(new StringOptionVM { Value = s });

			// Description, default (not kept for arrays), bounds, ref type, variants, type switch.
			field.Description = val?["description"]?.GetValue<string>() ?? "";
			var def = val?["default"];
			field.DefaultString = !field.IsArray && def is not null ? def.ToJsonString() : "";

			if (val?["minimum"] is JsonValue minNode &&
			    minNode.TryGetValue<double>(out var minV))
				field.MinString = minV.ToString(CultureInfo.InvariantCulture);
			if (val?["maximum"] is JsonValue maxNode &&
			    maxNode.TryGetValue<double>(out var maxV))
				field.MaxString = maxV.ToString(CultureInfo.InvariantCulture);

			field.RefTypeString = val?["x-toast-asset-type"]?.GetValue<string>()
				?? val?["x-toast-node-type"]?.GetValue<string>()
				?? "";

			if (val?["x-toast-variants"] is JsonArray variantsArr)
				foreach (var opt in variantsArr)
					if (opt?.GetValue<string>() is { } vs)
						field.Variants.Add(new StringOptionVM { Value = vs });

			if (val?["x-toast-type-switch"] is JsonObject switchNode) {
				field.UseTypeSwitch = true;
				field.TypeSwitchField = switchNode["field"]?.GetValue<string>() ?? "";
				if (switchNode["cases"] is JsonObject casesNode)
					foreach (var (caseValue, caseNode) in casesNode) {
						if (caseNode is not JsonObject co) continue;
						field.TypeSwitchCases.Add(new TypeSwitchCaseVM(this) {
							CaseValue = caseValue,
							TypeKey = co["type"]?.GetValue<string>() ?? "string",
							DefaultString = co["default"] is { } d ? d.ToJsonString() : ""
						});
					}
			}

			target.Add(field);
		}
	}

	[RelayCommand]
	private void SelectPropertiesTab() {
		ShowProperties = true;
		SaveSelectedTab("fields");
	}

	[RelayCommand]
	private void SelectTypesTab() {
		ShowProperties = false;
		SaveSelectedTab("types");
	}

	private void SaveSelectedTab(string tab) {
		if (m_toolState is null) return;
		m_toolState.SelectedTab = tab;
		m_toolState.Save();
	}

	[RelayCommand]
	private void AddField() {
		Fields.Add(new SchemaFieldItemVM(this) { Name = StructTypeVM.NextName(Fields) });
		IsDirty = true;
	}

	/**
	 * @brief Removes a struct type, fields that use it keep the name and save as a dangling `$ref`
	 * @param st  Type
	 */
	public void RemoveStructType(StructTypeVM st) {
		StructTypes.Remove(st);
		IsDirty = true;
		NotifyTypesChanged();
	}

	[RelayCommand]
	private void AddStructType() {
		StructTypes.Add(new StructTypeVM(this));
		IsDirty = true;
		NotifyTypesChanged();
	}

	[RelayCommand]

	/**
	 * @brief Writes through GitLockGuard and raises SchemaSaved (SaveCommand)
	 * @return Completes when written or declined
	 */
	private async Task Save() {
		if (string.IsNullOrEmpty(CurrentPath)) return;

		var text = SerializeDocument();
		if (!await GitLockGuard.SaveAsync(CurrentUid, CurrentPath, path => File.WriteAllTextAsync(path, text),
			    (uid, virtualPath) => OpenFile(uid, virtualPath)))
			return;

		IsDirty = false;
		SchemaSaved?.Invoke(ProjectContext.Resolve(CurrentPath));
	}

	private string SerializeDocument() {
		var root = new JsonObject {
			["$schema"] = "http://json-schema.org/draft-07/schema",
			["type"] = "object"
		};

		if (StructTypes.Count > 0) {
			var defs = new JsonObject();
			foreach (var st in StructTypes) {
				var stProps = new JsonObject();
				foreach (var f in st.Fields) stProps[f.Name] = BuildFieldNode(f);
				var defNode = new JsonObject { ["type"] = "object" };
				if (!string.IsNullOrEmpty(st.Discriminator))
					defNode["x-toast-discriminator"] = st.Discriminator;
				defNode["properties"] = stProps;
				defs[st.Name] = defNode;
			}

			root["definitions"] = defs;
		}

		if (!string.IsNullOrEmpty(RootDiscriminator))
			root["x-toast-discriminator"] = RootDiscriminator;

		var props = new JsonObject();
		foreach (var field in Fields) props[field.Name] = BuildFieldNode(field);
		root["properties"] = props;

		var options = new JsonSerializerOptions { WriteIndented = true };
		return root.ToJsonString(options);
	}

	/**
	 * @brief Offers to save before switching files or closing; deletes the autosave when it isn't needed
	 * @return False if canceled or the save failed
	 */
	public async Task<bool> ConfirmCloseCurrentAsync() {
		if (!IsDirty && HasContent) AutosaveService.Delete(CurrentUid, AssetTypeRegistry.GetExtension(CurrentPath));
		if (!IsDirty || !HasContent) return true;
		if (App.MainWindow is not { } owner) return true;
		var result = await new MessageModal(new ModalConfig(
			"Unsaved Changes",
			$"Save changes to '{FileName}'?",
			ModalButtons.OkNoCancel,
			OkLabel: "Save"
		)).ShowDialog<bool?>(owner);
		if (result is null) return false;
		if (result is true) {
			await Save();
			return !IsDirty;
		}

		AutosaveService.Delete(CurrentUid, AssetTypeRegistry.GetExtension(CurrentPath));
		return true;
	}

	/**
	 * @brief Converts one row to its JSON schema property
	 * @param field Row
	 * @return The property node
	 */
	private JsonObject BuildFieldNode(SchemaFieldItemVM field) {
		var node = new JsonObject();

		if (!string.IsNullOrEmpty(field.Description))
			node["description"] = field.Description;

		if (field.Variants.Count > 0) {
			var variantsArr = new JsonArray();
			foreach (var opt in field.Variants) variantsArr.Add(JsonValue.Create(opt.Value));
			node["x-toast-variants"] = variantsArr;
		}

		// A type-switched field writes only description, variants and the switch; no type at all.
		if (field.UseTypeSwitch) {
			if (!string.IsNullOrEmpty(field.TypeSwitchField) && field.TypeSwitchCases.Count > 0) {
				var casesObj = new JsonObject();
				foreach (var c in field.TypeSwitchCases) {
					var caseNode = new JsonObject { ["type"] = c.TypeKey };
					if (!string.IsNullOrEmpty(c.DefaultString))
						try {
							caseNode["default"] = JsonNode.Parse(c.DefaultString);
						} catch {
							caseNode["default"] = c.DefaultString;
						}

					casesObj[c.CaseValue] = caseNode;
				}

				node["x-toast-type-switch"] = new JsonObject {
					["field"] = field.TypeSwitchField,
					["cases"] = casesObj
				};
			}

			return node;
		}

		// Normal field: x-toast-type, ref type, bounds (not for arrays), default as JSON (or a plain
		// string if it doesn't parse).
		var typeKey = field.TypeKey;
		var xType = field.IsArray ? typeKey + "[]" : typeKey;
		node["x-toast-type"] = xType;

		if (!string.IsNullOrEmpty(field.RefTypeString)) {
			if (typeKey == "asset") node["x-toast-asset-type"] = field.RefTypeString;
			else if (typeKey == "node") node["x-toast-node-type"] = field.RefTypeString;
		}

		if (!field.IsArray && double.TryParse(field.MinString, NumberStyles.Float,
			    CultureInfo.InvariantCulture, out var minParsed))
			node["minimum"] = minParsed;
		if (!field.IsArray && double.TryParse(field.MaxString, NumberStyles.Float,
			    CultureInfo.InvariantCulture, out var maxParsed))
			node["maximum"] = maxParsed;

		if (!string.IsNullOrEmpty(field.DefaultString))
			try {
				node["default"] = JsonNode.Parse(field.DefaultString);
			} catch {
				node["default"] = field.DefaultString;
			}

		// serialize allowed values
		if (typeKey == "enum") {
			node["type"] = "string";
			var arr = new JsonArray();
			foreach (var opt in field.EnumOptions) arr.Add(JsonValue.Create(opt.Value));
			node["enum"] = arr;
			return node;
		}

		// Plain JSON schema typing so other tools can read the file: struct refs, or primitive types.
		var isStructRef = IsStructType(typeKey);
		if (isStructRef) {
			if (field.IsArray) {
				node["type"] = "array";
				node["items"] = new JsonObject { ["$ref"] = $"#/definitions/{typeKey}" };
			} else {
				node["$ref"] = $"#/definitions/{typeKey}";
			}
		} else {
			ApplyJsonSchemaType(node, typeKey, field.IsArray);
		}

		return node;
	}

	/**
	 * @brief Adds `type` (and item counts for vectors, a uid pattern for references)
	 * @param node     Property
	 * @param typeKey  Type
	 * @param isArray  Array of it
	 */
	private static void ApplyJsonSchemaType(JsonObject node, string typeKey, bool isArray) {
		var (jsonType, minItems, maxItems) = typeKey switch {
			"bool" => ("boolean", null, null),
			"int" => ("integer", null, null),
			"float" => ("number", null, null),
			"string" => ("string", null, null),
			"node" or "asset" => ("string", null, null),
			"vec2" => ("array", (int?)2, (int?)2),
			"vec3" => ("array", 3, 3),
			"color3" => ("array", 3, 3),
			"color4" => ("array", 4, 4),
			_ => ("string", null, null)
		};

		if (isArray) {
			node["type"] = "array";
			var items = new JsonObject { ["type"] = jsonType };
			if (minItems.HasValue) {
				items["minItems"] = minItems;
				items["maxItems"] = maxItems;
			}

			node["items"] = items;
		} else {
			node["type"] = jsonType;
			if (minItems.HasValue) {
				node["minItems"] = minItems;
				node["maxItems"] = maxItems;
			}

			if (typeKey is "node" or "asset") node["pattern"] = "^[A-Za-z0-9_-]{11}$";
		}
	}
}
