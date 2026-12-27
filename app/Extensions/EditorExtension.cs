/**
 * @file EditorExtension.cs
 * @author Xein
 * @date 08 Dec 2026
 * @brief The C# editor extension API: IEditorExtension, IEditorHost and the tool base classes an extension derives from
 * @ingroup editor_extensions
 */

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;

namespace editor.Extensions;

/**
 * @brief Entry point of an extension's editor half
 *
 * An extension gets C# editor code by putting a `.csproj` in an `editor/`
 * folder next to its manifest. When the extension is loaded, the editor
 * builds that project with `dotnet build` and loads the assembly into its
 * own collectible load context. It then creates the first non-abstract
 * class that implements this interface (with its public parameterless
 * constructor) and calls Register() once on the UI thread.
 *
 * Register everything through the host in Register(). Don't keep anything
 * alive past Unregister(): on every rebuild the old assembly is unloaded and
 * a fresh instance of the new one registers again, so statics, event
 * subscriptions on editor singletons and background threads that outlive
 * Unregister() keep the old assembly in memory or crash after the swap.
 *
 * @code
 * public sealed class MyExtension : IEditorExtension {
 *     public static IEditorHost? Host { get; private set; }
 *
 *     public void Register(IEditorHost host) {
 *         Host = host;
 *         host.AddToastTool(new MyTool());
 *     }
 *
 *     public void Unregister() => Host = null;
 * }
 * @endcode
 *
 * @ingroup editor_extensions
 * @mainthread
 * @see EditorExtensionManager, @ref tutorial_editor_tool
 */
public interface IEditorExtension {
	/**
	 * @brief Adds the extension's tools, asset types and extension points
	 *
	 * Runs on the UI thread right after the assembly loads, after every
	 * previous version of the extension was unregistered. An exception here
	 * fails the load and shows the message on its card in Project settings > Extensions.
	 *
	 * @param host  The extension's view of the editor; valid until Unregister()
	 */
	void Register(IEditorHost host);

	void Unregister() { }
}

/**
 * @brief The game build an IEditorHost.AddBuildStep() step works on
 * @param OutputDir  Folder with the finished game
 * @param Release    True for a release build, false for a development one
 * @param Log        Writes a line under the step's row
 * @return The record (doxygen reads positional records as functions)
 * @ingroup editor_extensions
 */
public sealed record GameBuild(string OutputDir, bool Release, Action<string> Log);

/**
 * @brief What the editor offers an extension during Register()
 *
 * Everything added through `Add*` belongs to the extension and is removed
 * automatically when it unloads, so extensions never unregister those
 * themselves. Things added after Register() returns are stored, but the
 * editor only announces tools, toolbar items and settings panels once, right
 * after Register(), so add them there.
 *
 * @ingroup editor_extensions
 * @see @ref tutorial_editor_tool, @ref tutorial_editor_ui
 */
public interface IEditorHost {
	string ExtensionId { get; }

	string ProjectPath { get; }

	string ExtensionFolder { get; }

	/**
	 * @brief Adds a tool to the viewport tool strip
	 * @param tool  Tool instance; one per extension load
	 */
	void AddTool(ViewportTool tool);

	/**
	 * @brief Adds a dockable panel (drawer, side dock or own window, by ToastTool.Placement)
	 * @param tool  Tool instance
	 */
	void AddToastTool(ToastTool tool);

	/**
	 * @brief Registers an asset type: extension, icon, chip, New menu entry and how it's created
	 *
	 * The type shows up in the asset browser, the New menu and asset pickers.
	 * When the engine also declares the type (a C++ asset loader with the
	 * same type name), the two merge into a ReflectedAsset: the engine's
	 * values win, the extension's fill whatever the engine leaves empty, and the
	 * extension's EditorTool, CreateAsync() and GenerateThumbnail() are used.
	 *
	 * @param type  Definition instance; see BaseAsset for what to override
	 */
	void AddAssetType(editor.Assets.Types.BaseAsset type);

	/**
	 * @brief Handles double-clicks on assets whose BaseAsset.EditorTool is @p editorTool
	 *
	 * Use it when the asset opens in something that isn't a ToastTool, like
	 * a separate window. Openers are checked before ToastTool.AssetTypes.
	 *
	 * @param editorTool  Value of BaseAsset.EditorTool to claim
	 * @param open        Called on the UI thread with the asset
	 */
	void AddEditorOpener(string editorTool, Action<ToastAsset> open);

	/**
	 * @brief Supplies a JSON schema built at runtime for some asset types, for the generic data editor
	 * @param schema  Provider
	 */
	void AddDynamicSchema(IDynamicSchema schema);

	/**
	 * @brief Handles an editor action button on a node in the inspector
	 *
	 * Node classes declare action buttons by id in their reflection; clicking
	 * one runs the handler registered under that id. Built-in actions win
	 * over extension ones with the same id. Exceptions are logged.
	 *
	 * @param id      Action id
	 * @param action  Gets the selected node; awaited, not blocking the UI
	 */
	void AddEditorAction(string id, Func<editor.Workspace.HierarchyElement, Task> action);

	/**
	 * @brief Adds a control to every workspace toolbar
	 * @param id      Unique id within the extension
	 * @param create  Factory; called once per workspace toolbar, so each toolbar gets its own control
	 * @param order   Lower comes first; ties sort by id
	 */
	void AddToolbarItem(string id, Func<Control> create, int order = 0);

	/**
	 * @brief Adds a small control to the right of Inspector fields
	 *
	 * @p create runs for every field on screen and for every element of an array field, so it should be quick
	 * and return null for the fields it has nothing for. It runs again when the Inspector shows another node,
	 * when the row is rebuilt and after RefreshInspector(). Fields of nodes inside a prefab instance get
	 * nothing, since they can't be edited there.
	 *
	 * @code
	 * host.AddFieldAccessory("dice", field => {
	 *     if (field.Kind != WidgetKind.Float) return null;
	 *     var button = new Button { Content = "?" };
	 *     button.Click += (_, _) => host.Log($"{field.ParameterName} is {field.Value}");
	 *     return button;
	 * });
	 * @endcode
	 *
	 * @param id      Unique id within the extension
	 * @param create  Factory; the field it gets works until the control leaves the Inspector
	 * @param order   Lower comes first; ties sort by id
	 */
	void AddFieldAccessory(string id, Func<IInspectorField, Control?> create, int order = 0);

	/**
	 * @brief Makes Inspector fields read-only while @p locked returns true for them
	 *
	 * Asked often, so only look things up you already have. Call RefreshInspector() when the answer changes.
	 * Locking an array stops adding, removing and reordering; its elements are asked about one by one.
	 *
	 * @param locked  Predicate, called on the UI thread
	 */
	void AddFieldLock(Func<IInspectorField, bool> locked);

	void RefreshInspector();

	/**
	 * @brief Lets asset slots of @p slotType also accept assets of @p acceptedType (drag and drop and the picker)
	 * @param slotType      Asset type a field asks for, e.g. `voxel_model`
	 * @param acceptedType  Extra type it takes, e.g. `node`
	 */
	void AddAssetCompatibility(string slotType, string acceptedType);

	/**
	 * @brief Adds a panel at the top of a project settings page
	 * @param pageKey  Page key, usually a settings group name like `renderer`
	 * @param create   Factory; called each time the page is shown
	 */
	void AddSettingsPanel(string pageKey, Func<Control> create);

	/**
	 * @brief Adds a step at the end of every game build, after `game.db` is written
	 *
	 * The step can change the shipped files, or stop the build by throwing. It gets its own row in the build's
	 * progress window.
	 *
	 * @param name  Row text, e.g. `turn on Steam DRM`
	 * @param run   Awaited on the UI thread, so move slow work to Task.Run
	 */
	void AddBuildStep(string name, Func<GameBuild, Task> run);

	/**
	 * @brief Binds a C export of a loaded extension, by default this extension's own native module
	 *
	 * Look it up when you call it rather than caching it for the whole
	 * session: a hot reload loads a new module and the old pointer dangles.
	 *
	 * @tparam TDelegate   Delegate type with `[UnmanagedFunctionPointer(CallingConvention.Cdecl)]`
	 * @param function     Export name
	 * @param extensionId  Other extension to look in; null for #ExtensionId
	 * @return The delegate, or null when the module or export isn't there
	 */
	TDelegate? Export<TDelegate>(string function, string? extensionId = null) where TDelegate : Delegate;

	/**
	 * @brief Runs @p work on the engine tick thread and waits for it, same as ToastEngine.OnTickThread()
	 * @tparam T    Result type
	 * @param work  Engine calls
	 * @return The result of @p work
	 */
	T OnTickThread<T>(Func<T> work);

	/**
	 * @brief Logs at info level, prefixed with `[extension id]`
	 * @param message  Text
	 */
	void Log(string message);

	/**
	 * @brief Logs a warning, prefixed with `[extension id]`
	 * @param message  Text
	 */
	void LogWarning(string message);
}

/**
 * @brief Builds the JSON schema of some asset types at runtime, from values in the asset itself
 *
 * The generic data editor normally takes a fixed schema from
 * BaseAsset.SchemaPath. A dynamic schema is rebuilt whenever
 * TriggerField() changes, so for example a material can show different
 * parameters for each shader it picks.
 *
 * @ingroup editor_extensions
 */
public interface IDynamicSchema {
	IReadOnlyList<string> AssetTypes { get; }

	/**
	 * @brief Title for the editor header
	 * @param assetType  Asset type
	 * @return Label
	 */
	string Label(string assetType);

	/**
	 * @brief Builds the schema for the current values
	 * @param assetType  Asset type
	 * @param values     The asset's current TOML values
	 * @return JSON schema text
	 */
	string Build(string assetType, Tomlyn.Model.TomlTable values);

	/**
	 * @brief Field whose change rebuilds the schema
	 * @param assetType  Asset type
	 * @return Field name
	 */
	string TriggerField(string assetType);

	/**
	 * @brief Lets the provider rewrite values before they're saved
	 * @param assetType  Asset type
	 * @param values     Values about to be written
	 * @return Replacement table, or null to save @p values as they are
	 */
	Tomlyn.Model.TomlTable? ToSave(string assetType, Tomlyn.Model.TomlTable values) => null;
}

/**
 * @brief A mode for the 3D viewport, shown as a toggle button in the viewport tool strip
 *
 * At most one viewport tool is active. While it is, the viewport hands it
 * pointer and key input first; returning true from OnPointer() or OnKey()
 * keeps the camera and gizmos from seeing that input.
 *
 * @code
 * sealed class PaintTool : ViewportTool {
 *     public override string Id => "paint";
 *     public override string Name => "Paint";
 *     public override string Icon => "Brush";
 *     public override bool OnPointer(ViewportPointer p) {
 *         if (p.Kind != ViewportPointerKind.Pressed || !p.Left) return false;
 *         MyExtension.Host?.Log($"paint at {p.U:0.00}, {p.V:0.00}");
 *         return true;
 *     }
 * }
 * @endcode
 *
 * @ingroup editor_extensions
 * @mainthread
 * @see ViewportToolHost
 */
public abstract class ViewportTool {
	public abstract string Id { get; }
	public abstract string Name { get; }

	public virtual string Icon => "Wrench";

	public virtual string Accent => string.Empty;

	public virtual int Order => 0;

	public virtual bool IsAvailable => true;

	/**
	 * @brief Control shown next to the strip while the tool is active, or null; called on every activation
	 * @return The options control
	 */
	public virtual Control? CreateOptions() => null;

	/**
	 * @brief The tool became active
	 * @param context  Lets the tool deactivate itself or set a status line
	 */
	public virtual void Activated(IViewportToolContext context) { }
	public virtual void Deactivated() { }

	/**
	 * @brief Pointer input over the viewport while active
	 * @param pointer  Position and buttons
	 * @return True to consume it
	 */
	public virtual bool OnPointer(ViewportPointer pointer) => false;

	/**
	 * @brief Key input while the viewport has focus and the tool is active
	 * @param e  Avalonia key event
	 * @return True to consume it
	 */
	public virtual bool OnKey(KeyEventArgs e) => false;
}

/**
 * @brief What happened to the pointer
 * @ingroup editor_extensions
 */
public enum ViewportPointerKind {
	Pressed,
	Moved,
	Released,
	Wheel
}

/**
 * @brief One pointer event in viewport coordinates
 * @param Kind        What happened
 * @param X           Pixels from the viewport's left edge
 * @param Y           Pixels from the top edge
 * @param U           X divided by Width, 0 to 1
 * @param V           Y divided by Height, 0 to 1
 * @param Width       Viewport width in pixels
 * @param Height      Viewport height in pixels
 * @param Left        Left button down; also true on the Released event of the left button
 * @param Right       Right button down
 * @param Middle      Middle button down
 * @param Modifiers   Keyboard modifiers
 * @param WheelDelta  Wheel delta for a Wheel event, 0 otherwise
 * @return The record
 * @ingroup editor_extensions
 */
public readonly record struct ViewportPointer(
	ViewportPointerKind Kind,
	double X,
	double Y,
	double U,
	double V,
	double Width,
	double Height,
	bool Left,
	bool Right,
	bool Middle,
	KeyModifiers Modifiers,
	double WheelDelta);

/**
 * @brief Handed to ViewportTool.Activated() so the tool can talk back to the viewport
 * @ingroup editor_extensions
 */
public interface IViewportToolContext {
	void Deactivate();

	/**
	 * @brief Sets the status line under the tool strip
	 * @param message  Text, or null to clear it
	 */
	void SetStatus(string? message);
}

/**
 * @brief Where a ToastTool docks
 * @ingroup editor_extensions
 */
public enum ToolPlacement {
	Toast,
	Side
}

/**
 * @brief A dockable panel provided by an extension
 *
 * The editor keeps a placeholder dockable (ExtensionToastDockable) per tool id
 * for the whole session, so the user's layout survives extension rebuilds. Each
 * load attaches the new tool instance and calls CreateView(); an unload
 * detaches it and the placeholder shows "Reloading the tool...". The tool
 * shows up in the Tools menu under its #Title.
 *
 * A tool that edits assets lists their types in #AssetTypes (or is named by
 * BaseAsset.EditorTool); double-clicking such an asset calls OpenAsset() and
 * brings the tool up. If it tracks unsaved work, override #IsDirty, Save(),
 * ConfirmClose() and #Document so it takes part in "save all" and the quit
 * prompt.
 *
 * @code
 * sealed class MyTool : ToastTool {
 *     public override string Id => "my_tool";
 *     public override string Title => "My Tool";
 *     public override string Icon => "Sparkles";
 *     public override Control CreateView() => new TextBlock { Text = "Hello from my tool" };
 * }
 * @endcode
 *
 * @ingroup editor_extensions
 * @mainthread
 * @see ExtensionToastDockable, ExtensionToolWindow, @ref tutorial_editor_tool
 */
public abstract class ToastTool {
	public abstract string Id { get; }
	public abstract string Title { get; }
	public virtual string Icon => "Puzzle";

	public virtual ToolPlacement Placement => ToolPlacement.Toast;

	public virtual bool OpenByDefault => false;

	public virtual IReadOnlyList<string> AssetTypes => [];

	/**
	 * @brief Builds the tool's content; called once per load, on the UI thread
	 *
	 * Exceptions are caught and the placeholder shows "The tool failed to
	 * create its view" with the message.
	 *
	 * @return The root control
	 */
	public abstract Control CreateView();

	/**
	 * @brief Opens an asset in the tool; can arrive before CreateView(), so buffer it if the view doesn't exist yet
	 * @param asset  The asset; ToastAsset.Definition is its BaseAsset
	 */
	public virtual void OpenAsset(ToastAsset asset) { }

	public virtual bool OpensInWindow => false;

	public virtual ToastDocument? Document => null;

	public virtual editor.Workspace.IAutosavable? Autosavable => null;

	public virtual bool IsDirty => false;

	/**
	 * @brief Asks the user about unsaved changes before closing the tool's window
	 * @return False to keep it open
	 */
	public virtual Task<bool> ConfirmClose() => Task.FromResult(true);

	/**
	 * @brief Writes unsaved changes; called from "save all" and the quit prompt
	 * @return Completes when saved
	 */
	public virtual Task Save() => Task.CompletedTask;

	/**
	 * @brief State to carry over an extension rebuild, e.g. the open file
	 * @return Any string, or null
	 */
	public virtual string? SaveState() => null;
	/**
	 * @brief Gets back what SaveState() returned, on the new instance after a rebuild
	 *
	 * Runs after CreateView(): the manager announces the tool, the dock attaches
	 * it and builds the view, then the saved state comes back, so the view and
	 * its view model can be used here directly.
	 *
	 * @param state  Saved string, or null
	 */
	public virtual void RestoreState(string? state) { }

	public virtual void Shown() { }
	public virtual void Hidden() { }
	public virtual void Disposed() { }
}

/**
 * @brief An asset handed to a tool or an opener
 * @param Uid                Asset UID
 * @param VirtualPath        Path like `assets://textures/rock.tmat`
 * @param Type               Asset type name
 * @param ContentSourcePath  Autosave file to load instead of the asset, when the user chose to recover one; otherwise null
 * @param Definition         The type's BaseAsset, typed as object
 * @return The record
 * @ingroup editor_extensions
 */
public readonly record struct ToastAsset(string Uid, string VirtualPath, string Type, string? ContentSourcePath, object? Definition = null);

/**
 * @brief The file a tool has open, for the unsaved-changes list
 * @param Path  Virtual or real path shown to the user
 * @param Uid   Asset UID
 * @return The record
 * @ingroup editor_extensions
 */
public readonly record struct ToastDocument(string Path, string Uid);

/**
 * @brief Toolbar entry registered with IEditorHost.AddToolbarItem()
 * @param ExtensionId  Owner
 * @param Id           Id within the extension
 * @param Create       Factory for one toolbar
 * @param Order        Sort key
 * @return The record
 * @ingroup editor_extensions
 */
public sealed record ToolbarItem(string ExtensionId, string Id, Func<Control> Create, int Order);

/**
 * @brief An Inspector field, or one element of an array field, as an extension sees it
 *
 * Use it on the UI thread. To change the value send a `NodeChangeParam` or `NodeChangeLuaParam` event, as the
 * Inspector does.
 *
 * @ingroup editor_extensions
 * @see IEditorHost.AddFieldAccessory()
 */
public interface IInspectorField {
	string NodeUid { get; }
	string ParameterName { get; }
	string Label { get; }
	bool IsLua { get; }
	bool ReadOnly { get; }
	editor.Workspace.WidgetKind Kind { get; }
	int? ElementIndex { get; }
	string Value { get; }

	/**
	 * @brief Whether the C++ field was declared with an attribute, e.g. `NoSerialize`
	 * @param name  Attribute name
	 * @return False for script variables
	 */
	bool HasAttribute(string name);

	event Action? ValueChanged;
}

/**
 * @brief Inspector control registered with IEditorHost.AddFieldAccessory()
 * @param ExtensionId  Owner
 * @param Id           Id within the extension
 * @param Create       Factory for one field
 * @param Order        Sort key
 * @return The record
 * @ingroup editor_extensions
 */
public sealed record FieldAccessory(string ExtensionId, string Id, Func<IInspectorField, Control?> Create, int Order);

/**
 * @brief Settings panel registered with IEditorHost.AddSettingsPanel()
 * @param ExtensionId  Owner
 * @param PageKey      Page it goes on
 * @param Create       Factory
 * @return The record
 * @ingroup editor_extensions
 */
public sealed record SettingsPanel(string ExtensionId, string PageKey, Func<Control> Create);
