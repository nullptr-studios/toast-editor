/**
 * @file AssetBox.cs
 * @author Xein
 * @date 24 Jun 2026
 * @brief Asset reference field: shows the asset's name and icon, opens a picker, accepts drops from the asset browser
 * @ingroup editor_components
 */

using System;
using System.IO;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using editor.Assets;
using editor.Assets.Types;
using editor.Components.Modals;
using editor.Extensions;
using editor.Workspace;
using Lucide.Avalonia;

namespace editor.Components.Elements;

/**
 * @brief Field that holds an asset UID and shows it as the asset's name, type icon and color
 *
 * Value is the UID string, bound two-way. The control resolves it through AssetDatabase::TryResolve()
 * every time Value or AssetType changes and whenever the asset database reloads, so renames show up
 * without rebinding. Three states:
 *
 * - resolved: file name without extension, icon and chip color from the AssetTypeRegistry entry
 * - empty: "(texture)" style placeholder in muted italics, or "(Asset)" with no AssetType
 * - missing: the UID doesn't resolve; "(name missing)" if we saw the name earlier, plus a 2 px red border
 *
 * Clicking the name of a resolved asset reveals it in the asset browser. Clicking the Package button
 * on the right (or the field when it's empty) opens the AssetList picker filtered to AssetType. With
 * the pointer over the field, Delete or Backspace clears it (not during play mode). Right-click gives
 * Select, Show in asset browser, Clear, and Copy/Paste when FieldCopyCommand/FieldPasteCommand are set.
 *
 * Drops are accepted when the dragged AssetDragRef's type matches AssetType, case-insensitively, after
 * normalizing C++ type names through the registry. A few extra pairs are allowed: a `material` slot
 * takes `material_instance`, a `material_texture` slot takes `texture` and `video`, and any pair an extension
 * registered with IEditorHost::AddAssetCompatibility().
 *
 * Default look (Resources/AssetBox.axaml): FiraCode Nerd Font 15, min height 34, padding 8, Bg1 body,
 * Bg4 button. Add the `compact-field` class to get the inspector's 13 px / 26 px variant.
 *
 * @code{.xml}
 * <elements:AssetBox Classes="compact-field"
 *                    AssetType="texture"
 *                    Value="{Binding TextureUid}" />
 * @endcode
 *
 * @mainthread
 * @see @ref editor_assets
 * @ingroup editor_components
 */
public sealed class AssetBox : TemplatedControl {
	public static readonly StyledProperty<string?> ValueProperty =
		AvaloniaProperty.Register<AssetBox, string?>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<string?> AssetTypeProperty =
		AvaloniaProperty.Register<AssetBox, string?>(nameof(AssetType));

	public static readonly StyledProperty<string?> SchemaProperty =
		AvaloniaProperty.Register<AssetBox, string?>(nameof(Schema));

	public static readonly StyledProperty<ICommand?> FieldCopyCommandProperty =
		AvaloniaProperty.Register<AssetBox, ICommand?>(nameof(FieldCopyCommand));

	public static readonly StyledProperty<ICommand?> FieldPasteCommandProperty =
		AvaloniaProperty.Register<AssetBox, ICommand?>(nameof(FieldPasteCommand));

	public static readonly DirectProperty<AssetBox, string?> DisplayNameProperty =
		AvaloniaProperty.RegisterDirect<AssetBox, string?>(nameof(DisplayName), o => o.m_displayName);

	public static readonly DirectProperty<AssetBox, bool> HasAssetProperty =
		AvaloniaProperty.RegisterDirect<AssetBox, bool>(nameof(HasAsset), o => o.m_hasAsset);

	public static readonly DirectProperty<AssetBox, bool> IsMissingProperty =
		AvaloniaProperty.RegisterDirect<AssetBox, bool>(nameof(IsMissing), o => o.m_isMissing);

	public static readonly DirectProperty<AssetBox, IBrush?> IconColorProperty =
		AvaloniaProperty.RegisterDirect<AssetBox, IBrush?>(nameof(IconColor), o => o.m_iconColor);

	public static readonly DirectProperty<AssetBox, LucideIconKind> IconKindProperty =
		AvaloniaProperty.RegisterDirect<AssetBox, LucideIconKind>(nameof(IconKind), o => o.m_iconKind);

	private readonly MenuItem m_clearItem;
	private readonly MenuItem m_copyItem;
	private readonly Separator m_clipboardSeparator;
	private readonly MenuItem m_pasteItem;
	private readonly MenuItem m_seeItem;

	private readonly MenuItem m_selectItem;

	private Border? m_pickerButton;

	private string? m_displayName;

	private bool m_hasAsset;

	private IBrush? m_iconColor;

	private LucideIconKind m_iconKind = LucideIconKind.Package;

	private bool m_isMissing;

	private TopLevel? m_keyHost;

	private string? m_lastKnownName;

	public AssetBox() {
		DragDrop.SetAllowDrop(this, true);
		AddHandler(DragDrop.DragOverEvent, OnDragOver);
		AddHandler(DragDrop.DropEvent, OnDrop);

		m_selectItem = new MenuItem { Header = "Select asset..." };
		m_selectItem.Click += (_, _) => OpenPicker();
		m_seeItem = new MenuItem { Header = "Show in asset browser" };
		m_seeItem.Click += (_, _) => ShowInBrowser();
		m_clearItem = new MenuItem { Header = "Clear", InputGesture = new KeyGesture(Key.Delete) };
		m_clearItem.Click += (_, _) => Clear();
		m_clipboardSeparator = new Separator { IsVisible = false };
		m_copyItem = new MenuItem { Header = "Copy", IsVisible = false };
		m_pasteItem = new MenuItem { Header = "Paste", IsVisible = false };

		var menu = new ContextMenu();
		menu.Items.Add(m_selectItem);
		menu.Items.Add(m_seeItem);
		menu.Items.Add(m_clearItem);
		menu.Items.Add(m_clipboardSeparator);
		menu.Items.Add(m_copyItem);
		menu.Items.Add(m_pasteItem);
		AsyncCommandMenu.Attach(menu);
		ContextMenu = menu;
	}

	public string? Value {
		get => GetValue(ValueProperty);
		set => SetValue(ValueProperty, value);
	}

	public string? AssetType {
		get => GetValue(AssetTypeProperty);
		set => SetValue(AssetTypeProperty, value);
	}

	public string? Schema {
		get => GetValue(SchemaProperty);
		set => SetValue(SchemaProperty, value);
	}

	public ICommand? FieldCopyCommand {
		get => GetValue(FieldCopyCommandProperty);
		set => SetValue(FieldCopyCommandProperty, value);
	}

	public ICommand? FieldPasteCommand {
		get => GetValue(FieldPasteCommandProperty);
		set => SetValue(FieldPasteCommandProperty, value);
	}

	public string? DisplayName {
		get => m_displayName;
		private set => SetAndRaise(DisplayNameProperty, ref m_displayName, value);
	}

	public bool HasAsset {
		get => m_hasAsset;
		private set => SetAndRaise(HasAssetProperty, ref m_hasAsset, value);
	}

	public bool IsMissing {
		get => m_isMissing;
		private set => SetAndRaise(IsMissingProperty, ref m_isMissing, value);
	}

	public IBrush? IconColor {
		get => m_iconColor;
		private set => SetAndRaise(IconColorProperty, ref m_iconColor, value);
	}

	public LucideIconKind IconKind {
		get => m_iconKind;
		private set => SetAndRaise(IconKindProperty, ref m_iconKind, value);
	}

	protected override Type StyleKeyOverride => typeof(AssetBox);

	/**
	 * @brief Subscribes to AssetDatabase.ReloadedDatabase and resolves the current value
	 * @param e  Attach args
	 */
	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
		base.OnAttachedToVisualTree(e);
		AssetDatabase.ReloadedDatabase += Refresh;
		Refresh();
	}

	/**
	 * @brief Unsubscribes from the static database event so the control can be collected
	 * @param e  Detach args
	 */
	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
		base.OnDetachedFromVisualTree(e);
		AssetDatabase.ReloadedDatabase -= Refresh;
		UnhookKeys();
	}

	/**
	 * @brief Re-resolves on Value/AssetType changes and refreshes the menu on IsEnabled or command changes
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == ValueProperty) {
			m_lastKnownName = null;
			Refresh();
		} else if (change.Property == AssetTypeProperty) {
			Refresh();
		} else if (change.Property == IsEnabledProperty) {
			UpdateMenu();
		} else if (change.Property == FieldCopyCommandProperty || change.Property == FieldPasteCommandProperty) {
			UpdateClipboardMenu();
		}
	}

	/**
	 * @brief Left click: reveal in the browser when clicking a resolved name, otherwise open the picker
	 * @param e  Press event
	 */
	protected override void OnPointerPressed(PointerPressedEventArgs e) {
		base.OnPointerPressed(e);
		if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		var onButton = m_pickerButton is { } button && new Rect(button.Bounds.Size).Contains(e.GetPosition(button));
		if (HasAsset && !onButton) ShowInBrowser();
		else OpenPicker();
		e.Handled = true;
	}

	/**
	 * @brief Finds PART_Button
	 * @param e  Template args
	 */
	protected override void OnApplyTemplate(TemplateAppliedEventArgs e) {
		base.OnApplyTemplate(e);
		m_pickerButton = e.NameScope.Find<Border>("PART_Button");
	}

	/**
	 * @brief Starts listening for Delete/Backspace while hovered
	 * @param e  Pointer event
	 */
	protected override void OnPointerEntered(PointerEventArgs e) {
		base.OnPointerEntered(e);
		HookKeys();
	}

	/**
	 * @brief Stops listening for Delete/Backspace
	 * @param e  Pointer event
	 */
	protected override void OnPointerExited(PointerEventArgs e) {
		base.OnPointerExited(e);
		UnhookKeys();
	}

	private void HookKeys() {
		if (m_keyHost is not null) return;
		m_keyHost = TopLevel.GetTopLevel(this);
		m_keyHost?.AddHandler(KeyDownEvent, OnHostKeyDown, RoutingStrategies.Tunnel);
	}

	private void UnhookKeys() {
		m_keyHost?.RemoveHandler(KeyDownEvent, OnHostKeyDown);
		m_keyHost = null;
	}

	/**
	 * @brief Clears the value on Delete or Backspace unless play mode is blocking shortcuts
	 * @param sender  The window
	 * @param e       Key event
	 */
	private void OnHostKeyDown(object? sender, KeyEventArgs e) {
		if (!IsEnabled || PlayModeShortcuts.Blocked || string.IsNullOrEmpty(Value) || e.Key is not (Key.Delete or Key.Back)) return;
		Clear();
		e.Handled = true;
	}

	private void Refresh() {
		// The inspector writes InspectorFormat.NullUid for "no asset", so treat it like empty.
		// Anything else that's set but doesn't resolve is a broken reference.
		var effectiveValue = Value == InspectorFormat.NullUid ? null : Value;
		var hasValue = !string.IsNullOrEmpty(effectiveValue);
		var path = "";
		var type = "";
		var resolved = hasValue && AssetDatabase.TryResolve(effectiveValue!, out path, out type);
		HasAsset = resolved;
		IsMissing = hasValue && !resolved;

		// Resolved: remember the name so we can still show it if the asset is deleted later, and
		// take the icon and color from the type registry. Missing: show the remembered name if we
		// have one. Empty: show the slot type as a hint.
		if (resolved) {
			var name = Path.GetFileNameWithoutExtension(path);
			m_lastKnownName = name;
			DisplayName = name;
			var def = AssetTypeRegistry.ByType(type);
			if (def is not null &&
			    Application.Current?.TryGetResource(def.ChipColor, ThemeVariant.Default, out var res) == true &&
			    res is IBrush defBrush)
				IconColor = defBrush;
			else
				IconColor = new SolidColorBrush(Color.Parse("#696969"));
			IconKind = def?.Icon ?? LucideIconKind.Package;
		} else if (IsMissing) {
			DisplayName = m_lastKnownName is not null ? $"({m_lastKnownName} missing)" : "(missing)";
		} else {
			DisplayName = string.IsNullOrEmpty(AssetType) ? "(Asset)" : $"({AssetType})";
		}

		UpdateMenu();
	}

	private void UpdateMenu() {
		m_selectItem.IsEnabled = IsEnabled;
		m_seeItem.IsEnabled = IsEnabled && HasAsset;
		m_clearItem.IsEnabled = IsEnabled && (HasAsset || IsMissing);
		UpdateClipboardMenu();
	}

	private void UpdateClipboardMenu() {
		var visible = FieldCopyCommand is not null || FieldPasteCommand is not null;
		m_clipboardSeparator.IsVisible = visible;
		m_copyItem.IsVisible = FieldCopyCommand is not null;
		m_copyItem.Command = FieldCopyCommand;
		m_pasteItem.IsVisible = FieldPasteCommand is not null;
		m_pasteItem.IsEnabled = IsEnabled;
		m_pasteItem.Command = FieldPasteCommand;
	}

	public const string MaterialTextureType = "material_texture";

	/**
	 * @brief Maps a type name to the registry's canonical type string
	 *
	 * Tries the registry type, then the C++ type name, then both case-insensitively. Unknown names come
	 * back unchanged so extension types still compare.
	 * @param type Raw AssetType
	 * @return Canonical type, @p type itself if unknown, or null for empty input
	 */
	private static string? NormalizeAssetType(string? type) {
		if (string.IsNullOrEmpty(type)) return null;
		var def = AssetTypeRegistry.ByType(type);
		if (def != null) return def.Type;
		def = AssetTypeRegistry.ByCppTypeName(type);
		if (def != null) return def.Type;
		def = AssetTypeRegistry.All.FirstOrDefault(a =>
			string.Equals(a.Type, type, StringComparison.OrdinalIgnoreCase) ||
			a.CppTypeNames.Any(n => n.Equals(type, StringComparison.OrdinalIgnoreCase)));
		return def?.Type ?? type;
	}

	/**
	 * @brief Opens the AssetList picker as a dialog and stores the picked UID
	 *
	 * The picker gets one extra accepted type: `material_instance` for material slots, `video` for material
	 * texture slots, otherwise the first extension compatibility entry for the slot. Only the first extension
	 * entry is used, so a slot with two registered extras only lists one of them here (drops accept both).
	 */
	private async void OpenPicker() {
		if (!IsEnabled || (TopLevel.GetTopLevel(this) as Window ?? App.MainWindow) is not { } owner) return;
		// The picker takes a main type plus one extra. material_texture isn't a real type, so it's
		// mapped to texture with video as the extra; material adds material_instance; anything else
		// asks the extensions for the first type they registered as compatible.
		var normalized = NormalizeAssetType(AssetType);
		// material slots also take video
		if (normalized == MaterialTextureType) normalized = "texture";
		var extra = normalized switch {
			"material" => "material_instance",
			{ } slot => EditorExtensionManager.Instance.AcceptedBy(slot).FirstOrDefault(),
			_ => null
		};
		if (AssetType == MaterialTextureType) extra = "video";
		var picked = await new AssetList(normalized, extra, Schema).ShowDialog<string?>(owner);
		if (picked is not null) Value = picked;
	}

	private void ShowInBrowser() {
		if (string.IsNullOrEmpty(Value)) return;
		MainWindowViewModel.Current?.ShowAssetBrowser();
		AssetBrowserViewModel.Current?.RevealAsset(Value!);
	}

	private void Clear() {
		if (IsEnabled) Value = null;
	}

	/**
	 * @param e  Drag event
	 * @return True if it carries an AssetDragRef this slot can take
	 */
	private bool IsAcceptable(DragEventArgs e) {
		return e.DataTransfer.TryGetValue(AssetDragData.Format) is { } a && Accepts(AssetType, a.Type);
	}

	/**
	 * @brief Whether a slot of type @p slotType takes an asset of type @p draggedType
	 *
	 * The same rule a single slot uses for drops; asset arrays use it to append dropped files.
	 * @param slotType    The slot's AssetType; empty takes anything
	 * @param draggedType The dragged asset's type
	 * @return True if it fits
	 */
	public static bool Accepts(string? slotType, string draggedType) {
		if (string.IsNullOrEmpty(slotType)) return true;
		var normalized = NormalizeAssetType(slotType) ?? slotType;
		return string.Equals(normalized, draggedType, StringComparison.OrdinalIgnoreCase)
			|| IsCompatibleType(normalized, draggedType);
	}

	/**
	 * @brief Checks the built-in extra pairs and extension compatibility
	 * @param boxType  Normalized slot type
	 * @param dragged  Dragged asset's type
	 * @return True if the slot takes it
	 */
	private static bool IsCompatibleType(string boxType, string dragged) {
		if (boxType == MaterialTextureType)
			return dragged is "texture" or "video";
		return (string.Equals(boxType, "material", StringComparison.OrdinalIgnoreCase)
				&& string.Equals(dragged, "material_instance", StringComparison.OrdinalIgnoreCase))
			|| EditorExtensionManager.Instance.Accepts(boxType, dragged);
	}

	/**
	 * @brief Shows the Copy cursor for acceptable drags and None otherwise
	 * @param sender  Unused
	 * @param e       Drag event
	 */
	private void OnDragOver(object? sender, DragEventArgs e) {
		e.DragEffects = IsEnabled && IsAcceptable(e) ? DragDropEffects.Copy : DragDropEffects.None;
		e.Handled = true;
	}

	/**
	 * @brief Stores the dropped asset's UID
	 * @param sender  Unused
	 * @param e       Drop event
	 */
	private void OnDrop(object? sender, DragEventArgs e) {
		if (IsEnabled && IsAcceptable(e) && e.DataTransfer.TryGetValue(AssetDragData.Format) is { } a) Value = a.Uid;
		e.Handled = true;
	}
}
