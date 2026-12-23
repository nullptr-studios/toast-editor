/**
 * @file GenericViewModel.cs
 * @author Xein
 * @brief The Data Editor: edits TOML data assets field by field, guided by a JSON schema when there is one
 * @ingroup editor_editors
 * @date 27 Jun 2026
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using editor.Assets;
using editor.Git;
using editor.Assets.Types;
using editor.Components.Modals;
using editor.Engine;
using editor.Workspace;
using Proto.Events;
using Tomlyn;
using Tomlyn.Model;

namespace editor.Editors;

/**
 * @brief View model of the Data Editor dock tool, which edits one TOML data asset at a time
 *
 * Opening: MainWindowViewModel switches on BaseAsset.EditorTool; "GenericEditor" (DataAsset,
 * ProjectSettingsAsset, reflected assets with a generic or schema editor) goes to
 * DockFactory.OpenGenericEditor(), which asks about unsaved changes and then calls OpenFile().
 * There's one instance, made by DockFactory with Id "GenericEditor".
 *
 * Where the field list comes from, checked in this order:
 * 1. An extension IDynamicSchema registered for the asset type builds the JSON schema from the
 *    current values, and rebuilds it when its trigger field changes.
 * 2. The asset type's fixed BaseAsset.SchemaPath (the schema picker is locked).
 * 3. A `schema = "<uid>"` key in the file, chosen with the schema picker.
 * 4. Nothing: free-form mode, one field per TOML key, types guessed, fields can be added.
 *
 * Schema-guided loading understands these JSON schema extensions: `x-toast-type` (with `[]`
 * for arrays and struct names from `definitions`), `x-toast-display-name`, `x-toast-unit`,
 * `x-toast-widget`, `x-toast-asset-type`, `x-toast-node-type`, `x-toast-variants` with
 * `x-toast-discriminator` (fields shown only for some values of an enum), and
 * `x-toast-type-switch` (a field whose type follows an enum).
 *
 * Saving writes visible fields only, keeps the `schema` key, and goes through GitLockGuard; a
 * extension's IDynamicSchema.ToSave() can replace the table first. Project settings skip the lock
 * and are merged over the existing file so keys the editor doesn't know survive.
 *
 * @code
 * // How an extension drives this editor for its own asset type (see IDynamicSchema):
 * host.AddDynamicSchema(new MySchemaProvider());   // AssetTypes => ["my_type"]
 * @endcode
 * @see SchemaViewModel, GenericFieldVM, ColorWheelsPanel
 * @mainthread
 * @ingroup editor_editors
 */
public partial class GenericViewModel : Tool, IAutosavable {
	[ObservableProperty] private string m_currentPath = "";
	[ObservableProperty] private string m_currentUid = "";
	[ObservableProperty] private BaseAsset? m_definition;
	[ObservableProperty] private string m_displayTitle = "Data Editor";
	private bool m_dynamicRebuildQueued;

	private bool m_dynamicSchema;
	private editor.Extensions.IDynamicSchema? m_dynamic;
	[ObservableProperty] private string m_fileName = "";
	[ObservableProperty] private bool m_isDirty;

	private bool m_loading;
	private string m_prevSchemaUid = "";
	[ObservableProperty] private string m_schemaLabel = "";
	[ObservableProperty] private bool m_schemaLocked;
	[ObservableProperty] private string m_schemaUid = "";

	public GenericViewModel() {
		Fields.CollectionChanged += (_, _) => {
			if (!m_loading) IsDirty = true;
		};

		if (Design.IsDesignMode) InitDesignData();
	}

	public ObservableCollection<GenericFieldVM> Fields { get; } = [];

	public bool HasContent => !string.IsNullOrEmpty(CurrentPath);
	public bool CanAddFields => !SchemaLocked && string.IsNullOrEmpty(SchemaUid);

	public static IReadOnlyList<string> AllFieldTypes => GenericFieldVM.AllFieldTypes;

	public bool IsAutosaveDirty => IsDirty && HasContent;

	public string? AutosaveFileName => HasContent ? CurrentUid + AssetTypeRegistry.GetExtension(CurrentPath) : null;

	/**
	 * @brief IAutosavable: writes the current document
	 * @param virtualPath  Autosave target
	 * @return Completes when written
	 */
	public Task WriteAutosaveAsync(string virtualPath) {
		return File.WriteAllTextAsync(ProjectContext.Resolve(virtualPath), SerializeDocument());
	}

	private void InitDesignData() {
		m_loading = true;
		SchemaLocked = false;
		SchemaLabel = "character";
		CurrentPath = "hero.toml";

		void Add(GenericFieldVM f) {
			f.NameEditable = false;
			f.NotifyDirty = () => { };
			Fields.Add(f);
		}

		Add(new GenericFieldVM { Name = "health", TypeKey = "int", IntVal = 100 });
		Add(new GenericFieldVM { Name = "speed", TypeKey = "float", FloatVal = 5.5f });
		Add(new GenericFieldVM { Name = "is_flying", TypeKey = "bool", BoolVal = false });
		Add(new GenericFieldVM { Name = "display_name", TypeKey = "string", StringVal = "Hero" });

		var factionF = new GenericFieldVM { Name = "faction", TypeKey = "enum", StringVal = "ally" };
		factionF.EnumAllowedValues = ["ally", "enemy", "neutral"];
		Add(factionF);

		Add(new GenericFieldVM { Name = "spawn_point", TypeKey = "vec2", X = 12f, Y = -3f });
		Add(new GenericFieldVM { Name = "velocity", TypeKey = "vec3", X = 0.1f, Y = -0.5f, Z = 2f });
		Add(new GenericFieldVM { Name = "tint", TypeKey = "color3", X = 1f, Y = 0.4f, Z = 0f });
		Add(new GenericFieldVM { Name = "glow", TypeKey = "color4", X = 0.8f, Y = 0.2f, Z = 1f, W = 0.5f });

		var statsF = new GenericFieldVM { Name = "stats", TypeKey = "object" };
		statsF.Children.Add(new GenericFieldVM { Name = "attack", TypeKey = "int", IntVal = 15, NameEditable = false });
		statsF.Children.Add(new GenericFieldVM { Name = "defense", TypeKey = "int", IntVal = 8, NameEditable = false });
		statsF.Children.Add(new GenericFieldVM
			{ Name = "crit", TypeKey = "float", FloatVal = 0.25f, NameEditable = false });
		Add(statsF);

		var tagsF = new GenericFieldVM { Name = "tags", TypeKey = "array", ArrayElementType = "string" };
		tagsF.Children.Add(new GenericFieldVM { TypeKey = "string", StringVal = "fighter", NameEditable = false });
		tagsF.Children.Add(new GenericFieldVM { TypeKey = "string", StringVal = "playable", NameEditable = false });
		Add(tagsF);

		m_loading = false;
		IsDirty = false;
	}

	/**
	 * @brief Updates FileName, the content flags and the title
	 * @param value  New path
	 */
	partial void OnCurrentPathChanged(string value) {
		FileName = Path.GetFileName(value);
		OnPropertyChanged(nameof(HasContent));
		OnPropertyChanged(nameof(CanAddFields));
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
	 * @brief Updates CanAddFields
	 * @param value  New value
	 */
	partial void OnSchemaLockedChanged(bool value) {
		OnPropertyChanged(nameof(CanAddFields));
	}

	private void UpdateTitle() {
		DisplayTitle = string.IsNullOrEmpty(FileName) ? "Data Editor"
			: IsDirty ? $"{FileName} *"
			: FileName;
	}

	/**
	 * @brief Reacts to the user picking or clearing a schema in the header
	 *
	 * Both actions erase the current fields, so with any fields present the user is asked first;
	 * canceling puts the old value back without re-running this handler. A new schema rebuilds the
	 * fields from its defaults.
	 * @param value New schema uid, or empty
	 */
	async partial void OnSchemaUidChanged(string value) {
		// OpenFile builds the fields itself so reacting here would add them twice
		if (SchemaLocked || m_loading) return;
		OnPropertyChanged(nameof(CanAddFields));

		// Clearing: confirm, wipe the fields, fall back to free-form.
		if (string.IsNullOrEmpty(value)) {
			if (Fields.Count > 0 && App.MainWindow is { } clearWin) {
				var ok = await new MessageModal(new ModalConfig(
					"Clear Schema",
					"Clearing the schema will erase all field data. Continue?",
					ModalButtons.OkCancel,
					OkLabel: "Clear"
				)).ShowDialog<bool?>(clearWin);
				if (ok is not true) {
					m_schemaUid = m_prevSchemaUid;
					OnPropertyChanged(nameof(SchemaUid));
					OnPropertyChanged(nameof(CanAddFields));
					return;
				}

				Fields.Clear();
				IsDirty = true;
			}

			SchemaLabel = "(no schema)";
			m_prevSchemaUid = "";
			return;
		}

		// Choosing: confirm if there's data, then rebuild from the schema's defaults.
		if (Fields.Count > 0 && App.MainWindow is { } owner) {
			var confirmed = await new MessageModal(new ModalConfig(
				"Change Schema",
				"Changing the schema will clear all existing field data. Continue?",
				ModalButtons.OkCancel,
				OkLabel: "Change Schema"
			)).ShowDialog<bool?>(owner);
			if (confirmed is not true) {
				m_schemaUid = "";
				OnPropertyChanged(nameof(SchemaUid));
				OnPropertyChanged(nameof(CanAddFields));
				return;
			}
		}

		Fields.Clear();
		IsDirty = true;

		if (!AssetDatabase.TryResolve(value, out var schemaVirtualPath, out _)) return;
		var schemaRealPath = ProjectContext.Resolve(schemaVirtualPath);
		if (!File.Exists(schemaRealPath)) return;

		SchemaLabel = Path.GetFileNameWithoutExtension(schemaVirtualPath);
		var (descriptors, definitions, rootDiscriminator) = ParseSchema(File.ReadAllText(schemaRealPath));
		LoadSchemaGuided(new TomlTable(), descriptors, definitions, rootDiscriminator);
		m_prevSchemaUid = value;
	}

	/**
	 * @brief Loads a data asset, replacing what's open; call it through DockFactory.OpenGenericEditor(), which handles unsaved changes
	 * @param uid Asset uid
	 * @param virtualPath Project-virtual path; saving writes here
	 * @param definition Asset type, which decides the schema
	 * @param contentSourceRealPath Read the content from this file instead (autosave recovery); the editor starts dirty
	 */
	public void OpenFile(string uid, string virtualPath, BaseAsset definition, string? contentSourceRealPath = null) {
		m_loading = true;
		CurrentUid = uid;
		CurrentPath = virtualPath;
		Definition = definition;
		Fields.Clear();

		// Work out where the schema comes from before reading the file.
		m_dynamic = editor.Extensions.EditorExtensionManager.Instance.DynamicSchemaFor(definition.Type);
		m_dynamicSchema = m_dynamic is not null;
		SchemaLocked = !string.IsNullOrEmpty(definition.SchemaPath) || m_dynamicSchema;

		var realPath = contentSourceRealPath ?? ProjectContext.Resolve(virtualPath);
		SchemaUid = "";
		m_prevSchemaUid = "";
		OnPropertyChanged(nameof(SchemaUid));
		OnPropertyChanged(nameof(CanAddFields));

		if (File.Exists(realPath))
			try {
				// Parse the TOML and pick a loader by schema source (see the class notes). A file that fails to
				// parse leaves the editor empty without telling the user; rough, but it never throws.
				var tomlText = File.ReadAllText(realPath);
				var table = TomlSerializer.Deserialize<TomlTable>(tomlText);

				if (!SchemaLocked && table!.TryGetValue("schema", out var savedUid)) {
					SchemaUid = savedUid?.ToString() ?? "";
					m_prevSchemaUid = SchemaUid;
				}

				OnPropertyChanged(nameof(SchemaUid));
				OnPropertyChanged(nameof(CanAddFields));

				if (m_dynamicSchema) {
					LoadDynamicSchema(table!);
				} else if (SchemaLocked) {
					var schemaPath = ProjectContext.Resolve(definition.SchemaPath);
					SchemaLabel = Path.GetFileNameWithoutExtension(definition.SchemaPath);
					if (File.Exists(schemaPath)) {
						var (descriptors, definitions, rootDiscriminator) = ParseSchema(File.ReadAllText(schemaPath));
						LoadSchemaGuided(table!, descriptors, definitions, rootDiscriminator);
					} else {
						LoadFreeForm(table!);
					}
				} else {
					if (!string.IsNullOrEmpty(SchemaUid) &&
					    AssetDatabase.TryResolve(SchemaUid, out var sVirtPath, out _)) {
						var sRealPath = ProjectContext.Resolve(sVirtPath);
						SchemaLabel = Path.GetFileNameWithoutExtension(sVirtPath);
						if (File.Exists(sRealPath)) {
							var (descriptors, definitions, rootDiscriminator) = ParseSchema(File.ReadAllText(sRealPath));
							LoadSchemaGuided(table!, descriptors, definitions, rootDiscriminator);
						} else {
							LoadFreeForm(table!);
						}
					} else {
						SchemaLabel = "(no schema)";
						LoadFreeForm(table!);
					}
				}
			} catch {
				// ignored
			}

		IsDirty = contentSourceRealPath != null;
		m_loading = false;
	}

	/**
	 * @brief One field per key with guessed types; the `schema` key is skipped
	 * @param table  File content
	 */
	private void LoadFreeForm(TomlTable table) {
		foreach (var (key, val) in table) {
			if (key == "schema") continue;
			var field = GenericFieldVM.FromToml(key, val);
			field.SetFieldTypesRecursive(GenericFieldVM.BasicFieldTypes);
			AddField(field);
		}
	}

	/**
	 * @brief Builds one field per schema property, filled from @p table or the property's default
	 *
	 * Type switches are collected while building and wired once all fields exist, because the controlling field may come
	 * later in the list.
	 * @param table              File content
	 * @param descriptors        Root properties
	 * @param definitions        Struct types
	 * @param rootDiscriminator  Root enum that selects variants, or empty
	 */
	private void LoadSchemaGuided(
		TomlTable table, List<SchemaFieldDescriptor> descriptors,
		Dictionary<string, StructDef> definitions, string rootDiscriminator = "") {
		var ctx = new LoadContext(definitions);
		foreach (var desc in descriptors) {
			object? tomlVal = table.TryGetValue(desc.Name, out var v) ? v : null;
			AddField(BuildField(desc, tomlVal, ctx));
		}

		WireTypeSwitches(ctx);
		WireVariantVisibility(Fields, rootDiscriminator);
	}

	/**
	 * @brief Makes the field for one schema property, recursing into structs and arrays
	 * @param desc     Property
	 * @param tomlVal  Value from the file, or null to use the default
	 * @param ctx      Struct table and pending type switches
	 * @return The field, with NameEditable false
	 */
	private GenericFieldVM BuildField(SchemaFieldDescriptor desc, object? tomlVal, LoadContext ctx) {
		// A TypeKey naming a definition is a struct; it's edited as an object with locked children.
		bool isStruct = ctx.Definitions.ContainsKey(desc.TypeKey);
		string vmType = isStruct ? "object" : desc.TypeKey;

		GenericFieldVM field;
		// Arrays: struct arrays get a factory so "+" adds a filled-in struct. Existing elements are
		// built one by one and inherit the property's enum options, bounds and ref type.
		if (desc.IsArray) {
			field = new GenericFieldVM {
				Name = desc.Name,
				TypeKey = "array",
				ArrayElementType = vmType
			};
			if (isStruct) {
				var capturedDef = ctx.Definitions[desc.TypeKey];
				field.ArrayItemFactory = () => {
					var item = new GenericFieldVM { TypeKey = "object", NameEditable = false, ChildrenLocked = true };
					LoadStructChildren(item, new TomlTable(), capturedDef, ctx);
					return item;
				};
			}

			IEnumerable? elements = tomlVal switch {
				TomlArray ta => ta,
				TomlTableArray tta => tta,
				_ => null
			};
			if (elements != null) {
				foreach (var elem in elements) {
					GenericFieldVM child;
					if (isStruct) {
						child = new GenericFieldVM { TypeKey = "object", NameEditable = false, ChildrenLocked = true };
						LoadStructChildren(child, elem as TomlTable ?? [], ctx.Definitions[desc.TypeKey], ctx);
					} else {
						child = GenericFieldVM.FromToml("", elem!, vmType);
						child.NameEditable = false;
						SetChildrenNameEditable(child, false);
					}

					if (desc.EnumOptions.Count > 0) child.EnumAllowedValues = desc.EnumOptions;
					if (desc.MinValue.HasValue) child.Minimum = desc.MinValue.Value;
					if (desc.MaxValue.HasValue) child.Maximum = desc.MaxValue.Value;
					child.RefType = desc.RefType;
					field.Children.Add(child);
				}
			}
		// Single struct, a plain value from the file, or a fresh value from the default.
		} else if (isStruct) {
			field = new GenericFieldVM { Name = desc.Name, TypeKey = "object", ChildrenLocked = true };
			LoadStructChildren(field, tomlVal as TomlTable ?? [], ctx.Definitions[desc.TypeKey], ctx);
		} else if (tomlVal is not null) {
			field = GenericFieldVM.FromToml(desc.Name, tomlVal, desc.TypeKey);
		} else {
			field = new GenericFieldVM { Name = desc.Name, TypeKey = desc.TypeKey };
			ApplyDefault(field, desc.DefaultStr);
		}

		// Copy the property's metadata onto the field.
		if (!desc.IsArray && desc.EnumOptions.Count > 0)
			field.EnumAllowedValues = desc.EnumOptions;

		if (desc.MinValue.HasValue) field.Minimum = desc.MinValue.Value;
		if (desc.MaxValue.HasValue) field.Maximum = desc.MaxValue.Value;

		field.RefType = desc.RefType;
		field.Variants = desc.Variants;
		field.DisplayName = desc.DisplayName;
		field.Unit = desc.Unit;
		field.Widget = desc.Widget;
		field.NameEditable = false;

		if (desc.TypeSwitch is not null)
			ctx.RegisterTypeSwitch(field, desc, tomlVal is not null);

		return field;
	}

	/**
	 * @brief Adds one child per struct member and forwards their dirty signals
	 * @param parent     Object field
	 * @param table      Its TOML table
	 * @param structDef  Struct type
	 * @param ctx        Load context
	 */
	private void LoadStructChildren(
		GenericFieldVM parent, TomlTable table,
		StructDef structDef, LoadContext ctx) {
		foreach (var desc in structDef.Fields) {
			object? tomlVal = table.TryGetValue(desc.Name, out var v) ? v : null;
			var child = BuildField(desc, tomlVal, ctx);
			child.NotifyDirty = () => parent.NotifyDirty?.Invoke();
			child.Children.CollectionChanged += (_, _) => parent.NotifyDirty?.Invoke();
			parent.Children.Add(child);
		}

		WireVariantVisibility(parent.Children, structDef.Discriminator);
	}

	/**
	 * @brief Shows each sibling only when the discriminator's value is in its Variants, and keeps that up to date
	 * @param siblings       Fields at one level
	 * @param discriminator  Name of the enum field, or empty
	 */
	private static void WireVariantVisibility(IEnumerable<GenericFieldVM> siblings, string discriminator) {
		if (string.IsNullOrEmpty(discriminator)) return;
		var fields = siblings as IReadOnlyList<GenericFieldVM> ?? siblings.ToList();
		var disc = fields.FirstOrDefault(c => c.Name == discriminator);
		if (disc is null) return;

		void Apply() {
			foreach (var sibling in fields) {
				if (ReferenceEquals(sibling, disc)) continue;
				sibling.VariantVisible = sibling.Variants.Count == 0 || sibling.Variants.Contains(disc.StringVal);
			}
		}

		disc.PropertyChanged += (_, e) => {
			if (e.PropertyName == nameof(GenericFieldVM.StringVal)) Apply();
		};
		Apply();
	}

	/**
	 * @brief Wires the collected type switches, then switches the context to wire new ones on the spot
	 * @param ctx  Load context
	 */
	private void WireTypeSwitches(LoadContext ctx) {
		foreach (var reg in ctx.PendingTypeSwitches) WireTypeSwitch(reg);
		ctx.PendingTypeSwitches.Clear();
		// items created later through ArrayItemFactory wire up on the spot
		ctx.WireImmediately = WireTypeSwitch;
	}

	/**
	 * @brief Retypes the field whenever its controlling root field changes, applying the case default; on load the
	 * default is only applied if the file had no value
	 * @param reg  Field and its switch
	 */
	private void WireTypeSwitch(TypeSwitchRegistration reg) {
		var sw = reg.Desc.TypeSwitch!;
		var controller = Fields.FirstOrDefault(f => f.Name == sw.Field);
		if (controller is null) return;

		void Apply(bool applyDefault) {
			if (!sw.Cases.TryGetValue(controller.StringVal, out var c)) return;
			reg.Vm.TypeKey = c.TypeKey;
			if (applyDefault) ApplyDefault(reg.Vm, c.DefaultStr);
		}

		controller.PropertyChanged += (_, e) => {
			if (e.PropertyName == nameof(GenericFieldVM.StringVal)) Apply(true);
		};
		Apply(!reg.HadValue);
	}

	/**
	 * @brief Adds a top-level field wired to IsDirty and removal
	 * @param field  Field
	 */
	private void AddField(GenericFieldVM field) {
		field.NotifyDirty = () => IsDirty = true;
		field.RemoveCallback = f => {
			Fields.Remove(f);
			IsDirty = true;
		};
		field.Children.CollectionChanged += (_, _) => IsDirty = true;
		Fields.Add(field);
	}

	/**
	 * @brief Sets NameEditable on every descendant
	 * @param vm        Root
	 * @param editable  Value
	 */
	private static void SetChildrenNameEditable(GenericFieldVM vm, bool editable) {
		foreach (var child in vm.Children) {
			child.NameEditable = editable;
			SetChildrenNameEditable(child, editable);
		}
	}

	/**
	 * @brief Parses a JSON default into the field's value slot; bad JSON is ignored
	 * @param field       Field
	 * @param defaultStr  JSON text
	 */
	private static void ApplyDefault(GenericFieldVM field, string defaultStr) {
		if (string.IsNullOrWhiteSpace(defaultStr)) return;
		try {
			var node = JsonNode.Parse(defaultStr);
			switch (field.TypeKey) {
				case "float": field.FloatVal = (float)(node?.GetValue<double>() ?? 0); break;
				case "int": field.IntVal = node?.GetValue<int>() ?? 0; break;
				case "bool": field.BoolVal = node?.GetValue<bool>() ?? false; break;
				case "string" or "enum": field.StringVal = node?.GetValue<string>() ?? ""; break;
				case "node" or "asset": field.RefUid = node?.GetValue<string>() ?? ""; break;
				case "vec2" or "vec3" or "color3" or "color4":
					if (node is JsonArray arr) {
						float At(int i) {
							return arr.Count > i ? (float)(arr[i]?.GetValue<double>() ?? 0) : 0f;
						}

						field.X = At(0);
						field.Y = At(1);
						field.Z = At(2);
						field.W = At(3);
					}

					break;
			}
		} catch { }
	}

	/**
	 * @brief Offers to save before the file is replaced or the tool closes
	 *
	 * A clean file also has its autosave deleted here. "Don't Save" deletes the autosave too.
	 * @return False if the user canceled, or saving failed and the file is still dirty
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
	 * @brief Rebuilds the fields after the open file's schema was saved in the Schema Editor
	 *
	 * Current values are carried over by name; fields the schema dropped disappear and new ones get
	 * defaults. Marks dirty only if the field count changed.
	 * @param schemaRealPath Absolute path of the saved schema; ignored unless it's this file's schema
	 */
	public void RefreshFromSchema(string schemaRealPath) {
		if (!HasContent) return;

		string? mySchemaPath = null;
		if (SchemaLocked && Definition is { SchemaPath: { } sp } && !string.IsNullOrEmpty(sp))
			mySchemaPath = ProjectContext.Resolve(sp);
		else if (!string.IsNullOrEmpty(SchemaUid) &&
		         AssetDatabase.TryResolve(SchemaUid, out var sVirt, out _))
			mySchemaPath = ProjectContext.Resolve(sVirt);

		if (mySchemaPath is null ||
		    !string.Equals(mySchemaPath, schemaRealPath, StringComparison.OrdinalIgnoreCase))
			return;

		var table = new TomlTable();
		foreach (var field in Fields.Where(f => f.VariantVisible)) table[field.Name] = field.ToTomlValue();

		int prevCount = Fields.Count;
		m_loading = true;
		Fields.Clear();
		var (descriptors, definitions, rootDiscriminator) = ParseSchema(File.ReadAllText(schemaRealPath));
		LoadSchemaGuided(table, descriptors, definitions, rootDiscriminator);
		m_loading = false;
		if (Fields.Count != prevCount) IsDirty = true;
	}

	/**
	 * @brief Asks the extension for a schema built from @p table and loads it
	 * @param table  Current values
	 */
	private void LoadDynamicSchema(TomlTable table) {
		var provider = m_dynamic!;
		var type = Definition!.Type;
		var schemaJson = provider.Build(type, table);
		SchemaLabel = provider.Label(type);

		var (descriptors, definitions, rootDiscriminator) = ParseSchema(schemaJson);
		LoadSchemaGuided(table, descriptors, definitions, rootDiscriminator);
		WireDynamicRebuild();
	}

	private void WireDynamicRebuild() {
		var triggerName = m_dynamic!.TriggerField(Definition!.Type);
		var trigger = Fields.FirstOrDefault(f => f.Name == triggerName);
		if (trigger is null) return;

		void OnItemChanged(object? sender, PropertyChangedEventArgs e) {
			if (e.PropertyName == nameof(GenericFieldVM.RefUid)) ScheduleDynamicRebuild();
		}

		if (!trigger.IsArray) {
			trigger.PropertyChanged += OnItemChanged;
		} else {
			foreach (var child in trigger.Children) child.PropertyChanged += OnItemChanged;
			trigger.Children.CollectionChanged += (_, e) => {
				if (e.NewItems != null)
					foreach (GenericFieldVM child in e.NewItems)
						child.PropertyChanged += OnItemChanged;
				ScheduleDynamicRebuild();
			};
		}
	}

	private void ScheduleDynamicRebuild() {
		if (m_loading || !m_dynamicSchema || m_dynamicRebuildQueued) return;
		m_dynamicRebuildQueued = true;
		Dispatcher.UIThread.Post(() => {
			m_dynamicRebuildQueued = false;
			RebuildDynamicSchema();
		});
	}

	private void RebuildDynamicSchema() {
		if (!m_dynamicSchema || !HasContent) return;

		var table = new TomlTable();
		foreach (var field in Fields.Where(f => f.VariantVisible)) table[field.Name] = field.ToTomlValue();

		m_loading = true;
		Fields.Clear();
		LoadDynamicSchema(table);
		m_loading = false;
		IsDirty = true;
	}

	[RelayCommand]
	private void AddField() {
		if (SchemaLocked) return;
		var field = new GenericFieldVM {
			Name = "new_field",
			TypeKey = "string",
			FieldTypes = GenericFieldVM.BasicFieldTypes
		};
		AddField(field);
		IsDirty = true;
	}

	[RelayCommand]
	/**
	 * @brief Writes the file (SaveCommand)
	 *
	 * Project settings write straight to disk and reload. Everything else goes through
	 * GitLockGuard.SaveAsync(), which may divert to Save As (then this reopens the new file).
	 * @return Completes when written or declined
	 */
	private async Task Save() {
		if (string.IsNullOrEmpty(CurrentPath)) return;

		if (Definition is ProjectSettingsAsset) {
			await File.WriteAllTextAsync(ProjectContext.Resolve(CurrentPath), SerializeDocument());
			ProjectContext.ReloadProjectSettings();
			IsDirty = false;
			return;
		}

		var text = SerializeDocument();
		var definition = Definition;
		if (await GitLockGuard.SaveAsync(CurrentUid, CurrentPath, path => File.WriteAllTextAsync(path, text),
			    (uid, virtualPath) => OpenFile(uid, virtualPath, GitLockGuard.DefinitionOf(virtualPath) ?? definition!)))
			IsDirty = false;
	}

	/**
	 * @brief Produces the TOML text to save
	 * @return The document, hidden variant fields are left out
	 */
	private string SerializeDocument() {
		// An extension can take over the whole document.
		if (m_dynamic is not null) {
			var values = new TomlTable();
			foreach (var field in Fields.Where(f => f.VariantVisible)) values[field.Name] = field.ToTomlValue();
			if (m_dynamic.ToSave(Definition!.Type, values) is { } toSave) return TomlSerializer.Serialize(toSave);
		}


		var table = new TomlTable();
		if (Definition is ProjectSettingsAsset) {
			var realPath = ProjectContext.Resolve(CurrentPath);
			if (File.Exists(realPath))
				try {
					// Project settings start from the file on disk so unknown keys survive.
					table = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(realPath)) ?? [];
				} catch {
				}
		}

		// The `schema` key: the user's choice, else whatever the file had, else the type's fixed
		// schema uid (so the engine can find it).
		if (!SchemaLocked && !string.IsNullOrEmpty(SchemaUid))
			table["schema"] = SchemaUid;
		else {
			var realPath = ProjectContext.Resolve(CurrentPath);
			if (File.Exists(realPath)) {
				try {
					var existing = TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(realPath));
					if (existing!.TryGetValue("schema", out var s)) table["schema"] = s;
				} catch {
					// ignored
				}
			}

			if (!table.ContainsKey("schema") && Definition is { SchemaPath: { Length: > 0 } schemaPath } and not ProjectSettingsAsset &&
			    MetaFile.ReadHeader(ProjectContext.Resolve(schemaPath)) is { } header)
				table["schema"] = header.Uid;
		}

		foreach (var field in Fields) {
			if (!field.VariantVisible) continue;
			table[field.Name] = field.ToTomlValue();
		}

		return TomlSerializer.Serialize(table);
	}

	/** @fn ParseSchema(string jsonText)
	 * @brief Reads a JSON schema into property descriptors and struct definitions
	 * @param jsonText Schema text
	 * @return (root properties, struct types by name, root discriminator); empty on bad JSON
	 */
	private static (List<SchemaFieldDescriptor> Fields, Dictionary<string, StructDef> Defs/**< Not a real member: part of the tuple doxygen splits out. */, string RootDiscriminator)
		ParseSchema(string jsonText) {
		var fields = new List<SchemaFieldDescriptor>();
		var defs = new Dictionary<string, StructDef>();
		var rootDiscriminator = "";
		try {
			var root = JsonNode.Parse(jsonText)?.AsObject();
			if (root is null) return (fields, defs, rootDiscriminator);

			if (root["definitions"] is JsonObject defsNode)
				foreach (var (typeName, typeNode) in defsNode)
					if (typeNode?["properties"] is JsonObject defProps)
						defs[typeName] = new StructDef(
							typeNode["x-toast-discriminator"]?.GetValue<string>() ?? "",
							ParseProperties(defProps));

			rootDiscriminator = root["x-toast-discriminator"]?.GetValue<string>() ?? "";

			if (root["properties"] is JsonObject props)
				fields = ParseProperties(props);
		} catch { }

		return (fields, defs, rootDiscriminator);
	}

	/**
	 * @param props  A `properties` object
	 * @return One descriptor per property
	 */
	private static List<SchemaFieldDescriptor> ParseProperties(JsonObject props) {
		var result = new List<SchemaFieldDescriptor>();
		foreach (var (key, val) in props) {
			// Type: `x-toast-type` (trailing [] for arrays) wins; a type switch blanks it; plain JSON
			// arrays take their item type; anything else falls back to string.
			var xType = val?["x-toast-type"]?.GetValue<string>() ?? "";
			bool isArray = xType.EndsWith("[]");
			string typeKey = isArray ? xType[..^2] : xType;

			var typeSwitch = ParseTypeSwitch(val?["x-toast-type-switch"]);

			if (typeSwitch is not null) {
				typeKey = "";
				isArray = false;
			} else if (string.IsNullOrEmpty(typeKey) && val?["type"]?.GetValue<string>() == "array") {
				isArray = true;
				typeKey = val["items"] is JsonObject items ? ItemsElementType(items) : "string";
			}

			if (string.IsNullOrEmpty(typeKey) && typeSwitch is null) typeKey = "string";

			// Enum options, bounds (exclusive bounds are treated as inclusive), variants and ref type.
			var enumOptions = new List<string>();
			if (typeKey == "enum" && val?["enum"] is JsonArray enumArr)
				foreach (var opt in enumArr)
					if (opt?.GetValue<string>() is { } s)
						enumOptions.Add(s);

			double? minValue = null, maxValue = null;
			if (val?["minimum"] is JsonValue minNode && minNode.TryGetValue<double>(out var minD)) minValue = minD;
			else if (val?["exclusiveMinimum"] is JsonValue exMinNode && exMinNode.TryGetValue<double>(out var exMinD))
				minValue = exMinD;
			if (val?["maximum"] is JsonValue maxNode && maxNode.TryGetValue<double>(out var maxD)) maxValue = maxD;
			else if (val?["exclusiveMaximum"] is JsonValue exMaxNode && exMaxNode.TryGetValue<double>(out var exMaxD))
				maxValue = exMaxD;

			var variants = new List<string>();
			if (val?["x-toast-variants"] is JsonArray varArr)
				foreach (var opt in varArr)
					if (opt?.GetValue<string>() is { } s)
						variants.Add(s);

			var refType = val?["x-toast-asset-type"]?.GetValue<string>()
				?? val?["x-toast-node-type"]?.GetValue<string>()
				?? "";

			result.Add(new SchemaFieldDescriptor(
				key,
				typeKey,
				isArray,
				val?["default"]?.ToJsonString() ?? "",
				val?["description"]?.GetValue<string>() ?? "",
				enumOptions,
				minValue,
				maxValue,
				variants,
				refType,
				typeSwitch
			) {
				DisplayName = val?["x-toast-display-name"]?.GetValue<string>() ?? "",
				Unit = val?["x-toast-unit"]?.GetValue<string>() ?? "",
				Widget = val?["x-toast-widget"]?.GetValue<string>() ?? ""
			});
		}

		return result;
	}

	/**
	 * @param items  An `items` object
	 * @return Element type from `x-toast-type`, a `$ref` struct name, or the JSON type
	 */
	private static string ItemsElementType(JsonObject items) {
		if (items["x-toast-type"]?.GetValue<string>() is { Length: > 0 } xt) return xt;
		if (items["$ref"]?.GetValue<string>() is { } refStr)
			return refStr[(refStr.LastIndexOf('/') + 1)..];
		return items["type"]?.GetValue<string>() switch {
			"boolean" => "bool",
			"integer" => "int",
			"number" => "float",
			"object" => "object",
			_ => "string"
		};
	}

	/**
	 * @param node  `x-toast-type-switch` value
	 * @return The switch, or null if it has no field or no cases
	 */
	private static TypeSwitchDescriptor? ParseTypeSwitch(JsonNode? node) {
		if (node is not JsonObject sw) return null;
		if (sw["field"]?.GetValue<string>() is not { Length: > 0 } field) return null;
		if (sw["cases"] is not JsonObject casesNode) return null;

		var cases = new Dictionary<string, TypeSwitchCase>();
		foreach (var (caseKey, caseVal) in casesNode) {
			if (caseVal is not JsonObject caseObj) continue;
			cases[caseKey] = new TypeSwitchCase(
				caseObj["type"]?.GetValue<string>() ?? "string",
				caseObj["default"]?.ToJsonString() ?? "");
		}

		return cases.Count > 0 ? new TypeSwitchDescriptor(field, cases) : null;
	}

	/**
	 * @brief State shared while building fields: struct types and type switches waiting to be wired
	 * @ingroup editor_editors
	 */
	private sealed class LoadContext(Dictionary<string, StructDef> definitions) {
		public Dictionary<string, StructDef> Definitions { get; } = definitions;
		public List<TypeSwitchRegistration> PendingTypeSwitches { get; } = [];
		public Action<TypeSwitchRegistration>? WireImmediately { get; set; }

		/**
		 * @brief Queues or wires a switch
		 * @param vm        Switched field
		 * @param desc      Its descriptor
		 * @param hadValue  The file had a value
		 */
		public void RegisterTypeSwitch(GenericFieldVM vm, SchemaFieldDescriptor desc, bool hadValue) {
			var reg = new TypeSwitchRegistration(vm, desc, hadValue);
			if (WireImmediately is not null) WireImmediately(reg);
			else PendingTypeSwitches.Add(reg);
		}
	}

	// A switched field, its descriptor, and whether the file had a value for it.
	private sealed record TypeSwitchRegistration(GenericFieldVM Vm, SchemaFieldDescriptor Desc, bool HadValue);
}
