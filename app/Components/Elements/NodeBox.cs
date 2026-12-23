/**
 * @file NodeBox.cs
 * @author Xein
 * @date 24 Jun 2026
 * @brief Field holding a reference to a scene node by uid, with a picker, drag-and-drop and a missing state
 * @ingroup editor_components
 */

using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using editor.Components.Modals;
using editor.Engine;
using editor.Workspace;

namespace editor.Components.Elements;

/**
 * @brief The node-reference counterpart of AssetBox: shows the referenced node's icon and name, or why it can't
 *
 * Value is the node uid. The box resolves it against HierarchyViewModel.Current and shows one of:
 * - the node's name, with its type icon tinted by its reflection color;
 * - "(Name missing)" (or "(missing)") when the uid no longer resolves; IsMissing is true and the
 *   template draws the warning state;
 * - "(NodeType)" or "(Node)" when empty.
 *
 * Interaction: left click opens the HierarchyTree picker filtered to NodeType and its subtypes.
 * Dropping a hierarchy node (NodeDragData) works when its type fits. Delete or Backspace clears it
 * while the pointer is over the box, unless play mode is blocking shortcuts. The context menu has
 * "Select node...", "See in hierarchy", "Clear" and, when the field commands are set, Copy/Paste.
 *
 * It refreshes on every HierarchyChanged, so renames show straight away.
 *
 * @code{.xml}
 * <elements:NodeBox Classes="compact-field"
 *                   Value="{Binding StringVal, Mode=TwoWay}"
 *                   NodeType="{Binding NodeType}" />
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public sealed class NodeBox : TemplatedControl {
	public static readonly StyledProperty<string?> ValueProperty =
		AvaloniaProperty.Register<NodeBox, string?>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<string?> NodeTypeProperty =
		AvaloniaProperty.Register<NodeBox, string?>(nameof(NodeType));

	public static readonly StyledProperty<ICommand?> FieldCopyCommandProperty =
		AvaloniaProperty.Register<NodeBox, ICommand?>(nameof(FieldCopyCommand));

	public static readonly StyledProperty<ICommand?> FieldPasteCommandProperty =
		AvaloniaProperty.Register<NodeBox, ICommand?>(nameof(FieldPasteCommand));

	public static readonly DirectProperty<NodeBox, string?> DisplayNameProperty =
		AvaloniaProperty.RegisterDirect<NodeBox, string?>(nameof(DisplayName), o => o.m_displayName);

	public static readonly DirectProperty<NodeBox, bool> HasNodeProperty =
		AvaloniaProperty.RegisterDirect<NodeBox, bool>(nameof(HasNode), o => o.m_hasNode);

	public static readonly DirectProperty<NodeBox, bool> IsMissingProperty =
		AvaloniaProperty.RegisterDirect<NodeBox, bool>(nameof(IsMissing), o => o.m_isMissing);

	public static readonly DirectProperty<NodeBox, IBrush?> IconColorProperty =
		AvaloniaProperty.RegisterDirect<NodeBox, IBrush?>(nameof(IconColor), o => o.m_iconColor);

	public static readonly DirectProperty<NodeBox, IBrush?> NodeIconProperty =
		AvaloniaProperty.RegisterDirect<NodeBox, IBrush?>(nameof(NodeIcon), o => o.m_nodeIcon);

	private readonly MenuItem m_clearItem;
	private readonly MenuItem m_copyItem;
	private readonly Separator m_clipboardSeparator;
	private readonly MenuItem m_pasteItem;
	private readonly MenuItem m_seeItem;

	private readonly MenuItem m_selectItem;

	private string? m_displayName;

	private bool m_hasNode;

	private IBrush? m_iconColor;

	private bool m_isMissing;

	private TopLevel? m_keyHost;
	private string? m_lastKnownName;

	private IBrush? m_nodeIcon;

	public NodeBox() {
		DragDrop.SetAllowDrop(this, true);
		AddHandler(DragDrop.DragOverEvent, OnDragOver);
		AddHandler(DragDrop.DropEvent, OnDrop);

		m_selectItem = new MenuItem { Header = "Select node..." };
		m_selectItem.Click += (_, _) => OpenPicker();
		m_seeItem = new MenuItem { Header = "See in hierarchy" };
		m_seeItem.Click += (_, _) => SeeInHierarchy();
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

	public string? NodeType {
		get => GetValue(NodeTypeProperty);
		set => SetValue(NodeTypeProperty, value);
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

	public bool HasNode {
		get => m_hasNode;
		private set => SetAndRaise(HasNodeProperty, ref m_hasNode, value);
	}

	public bool IsMissing {
		get => m_isMissing;
		private set => SetAndRaise(IsMissingProperty, ref m_isMissing, value);
	}

	public IBrush? IconColor {
		get => m_iconColor;
		private set => SetAndRaise(IconColorProperty, ref m_iconColor, value);
	}

	public IBrush? NodeIcon {
		get => m_nodeIcon;
		private set => SetAndRaise(NodeIconProperty, ref m_nodeIcon, value);
	}

	protected override Type StyleKeyOverride => typeof(NodeBox);

	/**
	 * @brief Subscribes to hierarchy changes and resolves the value
	 *
	 * Rough edge: it subscribes to whichever HierarchyViewModel is current at attach time. If the
	 * scene changes while the box stays attached it keeps listening to the old one.
	 * @param e Attachment arguments
	 */
	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
		base.OnAttachedToVisualTree(e);
		if (HierarchyViewModel.Current is { } h) h.HierarchyChanged += Refresh;
		Refresh();
	}

	/**
	 * @brief Unsubscribes and drops the key hook
	 * @param e  Attachment arguments
	 */
	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
		base.OnDetachedFromVisualTree(e);
		if (HierarchyViewModel.Current is { } h) h.HierarchyChanged -= Refresh;
		UnhookKeys();
	}

	/**
	 * @brief Re-resolves on Value or NodeType changes and refreshes the menu on enable or command changes, a new Value
	 * forgets the last known name
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == ValueProperty) {
			m_lastKnownName = null;
			Refresh();
		} else if (change.Property == NodeTypeProperty) {
			Refresh();
		} else if (change.Property == IsEnabledProperty) {
			UpdateMenu();
		} else if (change.Property == FieldCopyCommandProperty || change.Property == FieldPasteCommandProperty) {
			UpdateClipboardMenu();
		}
	}

	/**
	 * @brief Left click anywhere opens the picker
	 * @param e  Pointer arguments
	 */
	protected override void OnPointerPressed(PointerPressedEventArgs e) {
		base.OnPointerPressed(e);
		if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		OpenPicker();
		e.Handled = true;
	}

	/**
	 * @brief Starts listening for Delete/Backspace
	 * @param e  Pointer arguments
	 */
	protected override void OnPointerEntered(PointerEventArgs e) {
		base.OnPointerEntered(e);
		HookKeys();
	}

	/**
	 * @brief Stops listening for keys
	 * @param e  Pointer arguments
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
	 * @brief Clears on Delete or Backspace
	 * @param sender  The window
	 * @param e       Key arguments
	 */
	private void OnHostKeyDown(object? sender, KeyEventArgs e) {
		if (!IsEnabled || PlayModeShortcuts.Blocked || string.IsNullOrEmpty(Value) || e.Key is not (Key.Delete or Key.Back)) return;
		Clear();
		e.Handled = true;
	}

	private void Refresh() {
		// Resolve: empty, found, or set-but-missing.
		var hasValue = !string.IsNullOrEmpty(Value);
		var node = hasValue ? HierarchyViewModel.Current?.Find(Value!) : null;
		HasNode = node is not null;
		IsMissing = hasValue && node is null;

		if (node is not null) {
			m_lastKnownName = node.Name;
			DisplayName = node.Name;
		} else if (IsMissing) {
			DisplayName = m_lastKnownName is not null ? $"({m_lastKnownName} missing)" : "(missing)";
		} else {
			DisplayName = string.IsNullOrEmpty(NodeType) ? "(Node)" : $"({NodeType})";
		}

		// Icon and color come from the real node's type when there is one, otherwise from the
		// expected NodeType, so an empty field still hints at what it wants. Unknown icon names
		// fall back to Circle.png.
		var resolvedType = node?.Type ?? NodeType;
		var colorKey = ReflectionDatabase.ResolveColor(resolvedType);
		IconColor = Brush(colorKey);

		var iconName = ReflectionDatabase.ResolveIcon(resolvedType);
		try {
			NodeIcon = new ImageBrush(
				new Bitmap(AssetLoader.Open(new Uri($"avares://editor/Resources/node_icons/1x/{iconName}.png"))));
		} catch {
			NodeIcon = new ImageBrush(
				new Bitmap(AssetLoader.Open(new Uri("avares://editor/Resources/node_icons/1x/Circle.png"))));
		}

		UpdateMenu();
	}

	private void UpdateMenu() {
		m_selectItem.IsEnabled = IsEnabled;
		m_seeItem.IsEnabled = IsEnabled && HasNode;
		m_clearItem.IsEnabled = IsEnabled && (HasNode || IsMissing);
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

	private async void OpenPicker() {
		if (!IsEnabled || HierarchyViewModel.Current is not { } h || (TopLevel.GetTopLevel(this) as Window ?? App.MainWindow) is not { } owner) return;
		var picked = await new HierarchyTree(h.Root, null, NodeType).ShowDialog<string?>(owner);
		if (picked is not null) Value = picked;
	}

	private void SeeInHierarchy() {
		if (HierarchyViewModel.Current is { } h && !string.IsNullOrEmpty(Value) && h.Find(Value!) is { } node)
			h.SelectedNode = node;
	}

	private void Clear() {
		if (IsEnabled) Value = null;
	}

	/**
	 * @param e  Drag arguments
	 * @return True if a dragged node of a fitting type is present
	 */
	private bool IsAcceptable(DragEventArgs e) {
		return e.DataTransfer.TryGetValue(NodeDragData.Format) is { } el &&
			ReflectionDatabase.IsTypeOrSubtypeOf(el.Type, NodeType);
	}

	/**
	 * @brief Shows the copy cursor for acceptable nodes
	 * @param sender  This
	 * @param e       Drag arguments
	 */
	private void OnDragOver(object? sender, DragEventArgs e) {
		e.DragEffects = IsEnabled && IsAcceptable(e) ? DragDropEffects.Copy : DragDropEffects.None;
		e.Handled = true;
	}

	/**
	 * @brief Takes the dropped node's uid
	 * @param sender  This
	 * @param e       Drag arguments
	 */
	private void OnDrop(object? sender, DragEventArgs e) {
		if (IsEnabled && IsAcceptable(e) && e.DataTransfer.TryGetValue(NodeDragData.Format) is { } el) Value = el.Uid;
		e.Handled = true;
	}

	/**
	 * @param key  Theme resource key
	 * @return The brush, or null if missing
	 */
	private static IBrush? Brush(string key) {
		if (Application.Current?.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) == true)
			return r as IBrush;
		return null;
	}
}
