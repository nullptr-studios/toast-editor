/**
 * @file ArrayBox.cs
 * @author Xein
 * @date 24 Jun 2026
 * @brief List editor with drag-to-reorder, add and remove buttons, and copy/paste menus
 * @ingroup editor_components
 */

using System;
using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Lucide.Avalonia;

namespace editor.Components.Elements;

/**
 * @brief Editable list control: one templated row per item, with a grip to drag, an X to remove and an Add button
 *
 * Bind Items to any IList. If it also implements INotifyCollectionChanged (an ObservableCollection, say)
 * the "Empty" placeholder follows its count. The control edits the list in place: removing calls
 * `Items.Remove(item)` and a drag calls RemoveAt/Insert, so your view model sees ordinary collection
 * changes and can record undo from them.
 *
 * Each row's content comes from ItemTemplate, or if that's null, from the first DataTemplate up the
 * logical tree (and then the Application) that matches the item. That second path is what the inspector
 * relies on: it puts DataTemplates for its field view models in scope and leaves ItemTemplate unset.
 * Items can implement IRowSplittable, IRowVisible and IStructRow to change how their row is laid out.
 *
 * Add calls AddCommand if it's set and can execute, otherwise it calls ItemFactory and appends the
 * result. The Add button only shows when CanAddRemove is true and one of the two is set.
 *
 * Reordering only works within the same ArrayBox. The red insert line shows above or below the row
 * under the pointer depending on which half you're over.
 *
 * Style class `compact-array` (CompactStyles.axaml) drops the font to 13, the padding to 4 and the
 * spacing to the `CompactGap` resource. The default theme is in Resources/ArrayBox.axaml: Bg1 background,
 * corner radius 6, padding 6.
 *
 * @code{.xml}
 * <elements:ArrayBox Classes="compact-array"
 *                    Background="{StaticResource Bg1}"
 *                    Padding="6"
 *                    Items="{Binding Children, Mode=TwoWay}"
 *                    AddLabel="Add Item"
 *                    AddCommand="{Binding AddArrayItemCommand}"
 *                    CanReorder="True"
 *                    CanAddRemove="True" />
 * @endcode
 *
 * @mainthread The list is modified from UI event handlers; don't hand it a collection another thread writes to.
 * @ingroup editor_components
 */
public sealed class ArrayBox : TemplatedControl {
	private const double DragThreshold = 4;

	public static readonly StyledProperty<IList?> ItemsProperty =
		AvaloniaProperty.Register<ArrayBox, IList?>(nameof(Items), defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<IDataTemplate?> ItemTemplateProperty =
		AvaloniaProperty.Register<ArrayBox, IDataTemplate?>(nameof(ItemTemplate));

	public static readonly StyledProperty<bool> CanReorderProperty =
		AvaloniaProperty.Register<ArrayBox, bool>(nameof(CanReorder), true);

	public static readonly StyledProperty<bool> CanAddRemoveProperty =
		AvaloniaProperty.Register<ArrayBox, bool>(nameof(CanAddRemove), true);

	public static readonly StyledProperty<string> AddLabelProperty =
		AvaloniaProperty.Register<ArrayBox, string>(nameof(AddLabel), "Add");

	public static readonly StyledProperty<ICommand?> AddCommandProperty =
		AvaloniaProperty.Register<ArrayBox, ICommand?>(nameof(AddCommand));

	public static readonly StyledProperty<IBrush?> RowBackgroundProperty =
		AvaloniaProperty.Register<ArrayBox, IBrush?>(nameof(RowBackground));

	public static readonly StyledProperty<CornerRadius> RowCornerRadiusProperty =
		AvaloniaProperty.Register<ArrayBox, CornerRadius>(nameof(RowCornerRadius));

	public static readonly StyledProperty<Thickness> RowPaddingProperty =
		AvaloniaProperty.Register<ArrayBox, Thickness>(nameof(RowPadding));

	public static readonly StyledProperty<double> ItemSpacingProperty =
		AvaloniaProperty.Register<ArrayBox, double>(nameof(ItemSpacing), 4.0);

	public static readonly StyledProperty<ICommand?> CopyCommandProperty =
		AvaloniaProperty.Register<ArrayBox, ICommand?>(nameof(CopyCommand));

	public static readonly StyledProperty<ICommand?> PasteCommandProperty =
		AvaloniaProperty.Register<ArrayBox, ICommand?>(nameof(PasteCommand));

	public static readonly StyledProperty<ICommand?> CopyItemCommandProperty =
		AvaloniaProperty.Register<ArrayBox, ICommand?>(nameof(CopyItemCommand));

	public static readonly StyledProperty<ICommand?> PasteItemCommandProperty =
		AvaloniaProperty.Register<ArrayBox, ICommand?>(nameof(PasteItemCommand));

	public static readonly StyledProperty<ICommand?> AppendPasteCommandProperty =
		AvaloniaProperty.Register<ArrayBox, ICommand?>(nameof(AppendPasteCommand));

	private Border? m_activeLine;
	private Button? m_add;
	private TextBlock? m_empty;
	private IList? m_hookedItems;

	private ItemsControl? m_items;
	private PointerPressedEventArgs? m_pressArgs;

	private object? m_pressItem;
	private Point m_pressPoint;

	public IList? Items {
		get => GetValue(ItemsProperty);
		set => SetValue(ItemsProperty, value);
	}

	public IDataTemplate? ItemTemplate {
		get => GetValue(ItemTemplateProperty);
		set => SetValue(ItemTemplateProperty, value);
	}

	public bool CanReorder {
		get => GetValue(CanReorderProperty);
		set => SetValue(CanReorderProperty, value);
	}

	public bool CanAddRemove {
		get => GetValue(CanAddRemoveProperty);
		set => SetValue(CanAddRemoveProperty, value);
	}

	public string AddLabel {
		get => GetValue(AddLabelProperty);
		set => SetValue(AddLabelProperty, value);
	}

	public ICommand? AddCommand {
		get => GetValue(AddCommandProperty);
		set => SetValue(AddCommandProperty, value);
	}

	public IBrush? RowBackground {
		get => GetValue(RowBackgroundProperty);
		set => SetValue(RowBackgroundProperty, value);
	}

	public CornerRadius RowCornerRadius {
		get => GetValue(RowCornerRadiusProperty);
		set => SetValue(RowCornerRadiusProperty, value);
	}

	public Thickness RowPadding {
		get => GetValue(RowPaddingProperty);
		set => SetValue(RowPaddingProperty, value);
	}

	public double ItemSpacing {
		get => GetValue(ItemSpacingProperty);
		set => SetValue(ItemSpacingProperty, value);
	}

	public ICommand? CopyCommand {
		get => GetValue(CopyCommandProperty);
		set => SetValue(CopyCommandProperty, value);
	}

	public ICommand? PasteCommand {
		get => GetValue(PasteCommandProperty);
		set => SetValue(PasteCommandProperty, value);
	}

	public ICommand? CopyItemCommand {
		get => GetValue(CopyItemCommandProperty);
		set => SetValue(CopyItemCommandProperty, value);
	}

	public ICommand? PasteItemCommand {
		get => GetValue(PasteItemCommandProperty);
		set => SetValue(PasteItemCommandProperty, value);
	}

	public ICommand? AppendPasteCommand {
		get => GetValue(AppendPasteCommandProperty);
		set => SetValue(AppendPasteCommandProperty, value);
	}

	public Func<object?>? ItemFactory { get; set; }

	protected override Type StyleKeyOverride => typeof(ArrayBox);

	/**
	 * @brief Grabs PART_Items, PART_Add and PART_Empty and wires them up
	 * @param e  Template args
	 */
	protected override void OnApplyTemplate(TemplateAppliedEventArgs e) {
		base.OnApplyTemplate(e);
		if (m_add != null) m_add.Click -= OnAddClick;

		m_items = e.NameScope.Find<ItemsControl>("PART_Items");
		m_add = e.NameScope.Find<Button>("PART_Add");
		m_empty = e.NameScope.Find<TextBlock>("PART_Empty");

		if (m_items != null) {
			m_items.ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Spacing = ItemSpacing });
			m_items.ItemTemplate = new FuncDataTemplate<object>((item, _) => BuildRow(item));
			m_items.ItemsSource = Items;
		}

		RehookItems();
		UpdateEmptyVisibility();

		if (m_add != null) {
			m_add.Click += OnAddClick;
			m_add.IsVisible = CanAddRemove && (ItemFactory != null || AddCommand != null);
			m_add.ContextMenu = AppendPasteCommand is not null ? BuildAppendMenu() : null;
		}
		UpdateClipboardMenu();
	}

	/**
	 * @brief Pushes property changes into the template parts
	 *
	 * Changing ItemTemplate, CanReorder, CanAddRemove or any of the clipboard commands rebuilds every row, since
	 * those are baked into the row controls.
	 * @param change The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (m_items is null) return;

		if (change.Property == ItemsProperty) {
			m_items.ItemsSource = Items;
			RehookItems();
			UpdateEmptyVisibility();
		} else if (change.Property == ItemTemplateProperty) {
			m_items.ItemTemplate = new FuncDataTemplate<object>((item, _) => BuildRow(item));
		} else if (change.Property == ItemSpacingProperty && m_items != null) {
			m_items.ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Spacing = ItemSpacing });
		} else if (change.Property == CanAddRemoveProperty || change.Property == CanReorderProperty) {
			if (m_add != null) m_add.IsVisible = CanAddRemove && (ItemFactory != null || AddCommand != null);
			m_items.ItemTemplate = new FuncDataTemplate<object>((item, _) => BuildRow(item));
		} else if ((change.Property == IsEnabledProperty || change.Property == AddCommandProperty) && m_add != null) {
			m_add.IsVisible = CanAddRemove && (ItemFactory != null || AddCommand != null);
		} else if (change.Property == CopyCommandProperty || change.Property == PasteCommandProperty ||
		           change.Property == CopyItemCommandProperty || change.Property == PasteItemCommandProperty ||
		           change.Property == AppendPasteCommandProperty) {
			UpdateClipboardMenu();
			if (m_items != null) m_items.ItemTemplate = new FuncDataTemplate<object>((item, _) => BuildRow(item));
		}
	}

	/**
	 * @brief Runs AddCommand, or appends ItemFactory()'s result when there's no executable command
	 * @param sender  Unused
	 * @param e       Unused
	 */
	private void OnAddClick(object? sender, RoutedEventArgs e) {
		if (AddCommand?.CanExecute(null) == true) {
			AddCommand.Execute(null);
			return;
		}

		if (ItemFactory is { } factory && Items is { } list && factory() is { } item) list.Add(item);
	}

	private void RehookItems() {
		if (m_hookedItems is INotifyCollectionChanged oldIncc) oldIncc.CollectionChanged -= OnItemsCollectionChanged;
		m_hookedItems = Items;
		if (m_hookedItems is INotifyCollectionChanged newIncc) newIncc.CollectionChanged += OnItemsCollectionChanged;
	}

	/**
	 * @brief Keeps the "Empty" placeholder in step with the list
	 * @param sender  The list
	 * @param e       Change details (unused)
	 */
	private void OnItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) {
		UpdateEmptyVisibility();
	}

	private void UpdateEmptyVisibility() {
		if (m_empty != null) m_empty.IsVisible = Items is not { Count: > 0 };
	}

	/**
	 * @brief Finds the first DataTemplate that matches @p item, walking up the logical parents and then the Application
	 *
	 * Avalonia would normally do this itself, but rows here are built by hand inside a FuncDataTemplate,
	 * so we repeat the lookup.
	 * @param item Row item to match
	 * @return The matching template, or null
	 */
	private IDataTemplate? FindAmbientTemplate(object item) {
		Control? host = this;
		while (host != null) {
			if (host is IDataTemplateHost dth)
				foreach (var t in dth.DataTemplates)
					if (t.Match(item))
						return t;
			host = host.Parent as Control;
		}

		if (Application.Current is IDataTemplateHost app)
			foreach (var t in app.DataTemplates)
				if (t.Match(item))
					return t;
		return null;
	}

	/**
	 * @brief Picks the struct, split or single layout for @p item and builds its row
	 * @param item  Row item
	 * @return The finished row control
	 */
	private Control BuildRow(object item) {
		if (item is IStructRow { IsStructRow: true } sr && sr.StructKeys is { Count: > 0 } keys)
			return BuildStructRow(item, keys);

		var template = ItemTemplate ?? FindAmbientTemplate(item);
		var builtContent = template?.Build(item);

		var shouldSplit = item is IRowSplittable r && r.ShouldSplitRow;
		if (builtContent is StackPanel { Children.Count: > 1 } sp && (CanReorder || CanAddRemove)
		    && shouldSplit)
			return BuildSplitRow(item, sp);

		return BuildSingleRow(item, builtContent);
	}

	/**
	 * @brief Moves @p sp's first child next to the grip and puts the rest below, full width
	 * @param item  Row item
	 * @param sp    Built template content; modified in place
	 * @return The wrapped row
	 */
	private Control BuildSplitRow(object item, StackPanel sp) {
		var rowSpacing = sp.Spacing;
		var firstChild = sp.Children[0];
		sp.Children.RemoveAt(0);

		var outerGrid = new Grid {
			RowDefinitions = new RowDefinitions("Auto,Auto"),
			ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
			ColumnSpacing = 6,
			RowSpacing = rowSpacing
		};

		var grip = MakeGrip(item);
		Grid.SetRow(grip, 0);
		Grid.SetColumn(grip, 0);
		outerGrid.Children.Add(grip);

		Grid.SetRow(firstChild, 0);
		Grid.SetColumn(firstChild, 1);
		outerGrid.Children.Add(firstChild);

		var remove = MakeRemoveButton(item);
		Grid.SetRow(remove, 0);
		Grid.SetColumn(remove, 2);
		outerGrid.Children.Add(remove);

		if (sp.Children.Count > 0) {
			Grid.SetRow(sp, 1);
			Grid.SetColumnSpan(sp, 3);
			outerGrid.Children.Add(sp);
		}

		return WrapRow(item, outerGrid);
	}

	/**
	 * @brief Lays out grip, content and remove button in one line
	 * @param item          Row item
	 * @param builtContent  Template output, or null to fall back to a ContentControl
	 * @return The wrapped row
	 */
	private Control BuildSingleRow(object item, Control? builtContent) {
		var grid = new Grid {
			ColumnSpacing = 6,
			ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
		};

		var grip = MakeGrip(item);
		Grid.SetColumn(grip, 0);
		grid.Children.Add(grip);

		var content = builtContent ?? new ContentControl { Content = item, ContentTemplate = ItemTemplate };
		Grid.SetColumn(content, 1);
		grid.Children.Add(content);

		var remove = MakeRemoveButton(item);
		Grid.SetColumn(remove, 2);
		grid.Children.Add(remove);

		return WrapRow(item, grid);
	}

	/**
	 * @brief Builds the Bg3 card for an IStructRow: first key beside the grip, the others under it
	 * @param item  Row item
	 * @param keys  Its StructKeys; must have at least one entry
	 * @return The wrapped row
	 */
	private Control BuildStructRow(object item, IList keys) {
		var grid = new Grid {
			RowDefinitions = new RowDefinitions("Auto,Auto"),
			ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
			ColumnSpacing = 6,
			RowSpacing = 0
		};

		// Same three-column header as the other layouts (grip | content | remove), but the content
		// slot holds the struct's first field rather than a value editor of the element itself.
		var grip = MakeGrip(item);
		Grid.SetRow(grip, 0);
		Grid.SetColumn(grip, 0);
		grid.Children.Add(grip);

		// Each key is templated on its own and gets its own DataContext, because the row-level
		// DataContext is the struct element, not the field.
		var firstKey = BuildKey(keys[0]!);
		firstKey.DataContext = keys[0];
		BindRowVisibility(firstKey, keys[0]!);
		Grid.SetRow(firstKey, 0);
		Grid.SetColumn(firstKey, 1);
		grid.Children.Add(firstKey);

		var remove = MakeRemoveButton(item);
		Grid.SetRow(remove, 0);
		Grid.SetColumn(remove, 2);
		grid.Children.Add(remove);

		// Remaining fields go in a full-width body under the header. Spacing is done with a 4 px top
		// margin per key instead of StackPanel.Spacing so hidden keys (IRowVisible) leave no gap.
		if (keys.Count > 1) {
			var body = new StackPanel { Spacing = 0 };
			for (var i = 1; i < keys.Count; i++) {
				var keyItem = keys[i]!;
				var keyControl = BuildKey(keyItem);
				keyControl.DataContext = keyItem;
				keyControl.Margin = new Thickness(0, 4, 0, 0);
				BindRowVisibility(keyControl, keyItem);
				body.Children.Add(keyControl);
			}

			Grid.SetRow(body, 1);
			Grid.SetColumnSpan(body, 3);
			grid.Children.Add(body);
		}

		// The card replaces RowBackground for struct rows; padding follows the compact-array class.
		var card = new Border {
			Background = Brush("Bg3"),
			CornerRadius = new CornerRadius(6),
			Padding = new Thickness(Classes.Contains("compact-array") ? 6 : 8),
			Child = grid
		};
		// container RowBackground is null
		return WrapRow(item, card);
	}

	/**
	 * @brief Templates one struct key
	 * @param keyItem  Field model
	 * @return Its control, or a bare ContentControl when no template matches
	 */
	private Control BuildKey(object keyItem) {
		var template = ItemTemplate ?? FindAmbientTemplate(keyItem);
		return template?.Build(keyItem) ?? new ContentControl { Content = keyItem };
	}

	/**
	 * @brief Mirrors IRowVisible.RowVisible onto @p target's IsVisible
	 *
	 * The PropertyChanged handler is never removed, so it lives as long as the item does. Rows are rebuilt
	 * often enough that this leaks a few closures per item; harmless in practice, but worth knowing.
	 * @param target Control to show or hide
	 * @param item Row item; ignored unless it implements IRowVisible
	 */
	private static void BindRowVisibility(Control target, object item) {
		if (item is not IRowVisible rv) return;
		target.IsVisible = rv.RowVisible;
		if (item is INotifyPropertyChanged inpc)
			inpc.PropertyChanged += (_, e) => {
				if (e.PropertyName == nameof(IRowVisible.RowVisible)) target.IsVisible = rv.RowVisible;
			};
	}

	/**
	 * @brief Builds the GripVertical handle that starts a reorder drag
	 * @param item  Row item it drags
	 * @return The grip, hidden when CanReorder is false
	 */
	private Border MakeGrip(object item) {
		var grip = new Border {
			Background = Brushes.Transparent,
			Cursor = new Cursor(StandardCursorType.SizeAll),
			Padding = new Thickness(2),
			VerticalAlignment = VerticalAlignment.Center,
			IsVisible = CanReorder,
			Child = new LucideIcon {
				Kind = LucideIconKind.GripVertical,
				Size = 16,
				StrokeWidth = 2,
				Foreground = Brush("TextMuted")
			}
		};
		grip.PointerPressed += (_, e) => OnGripPressed(item, e);
		grip.PointerMoved += OnGripMoved;
		grip.PointerReleased += OnGripReleased;
		return grip;
	}

	/**
	 * @brief Builds the 20x20 X button that removes @p item from Items
	 * @param item  Row item
	 * @return The button, hidden when CanAddRemove is false
	 */
	private Button MakeRemoveButton(object item) {
		var btn = new Button {
			Width = 20,
			Height = 20,
			Padding = new Thickness(0),
			Background = Brushes.Transparent,
			BorderThickness = new Thickness(0),
			CornerRadius = new CornerRadius(6),
			Cursor = new Cursor(StandardCursorType.Hand),
			VerticalAlignment = VerticalAlignment.Center,
			IsVisible = CanAddRemove,
			Content = new LucideIcon {
				Kind = LucideIconKind.X,
				Size = 16,
				StrokeWidth = 2.5,
				Foreground = Brush("TextMuted")
			}
		};
		btn.Click += (_, _) => Items?.Remove(item);
		return btn;
	}

	/**
	 * @brief Adds the optional row Border, the two insert lines, the element context menu and the drop handlers
	 * @param item        Row item
	 * @param rowContent  Laid-out row
	 * @return The outer row Grid
	 */
	private Control WrapRow(object item, Control rowContent) {
		var wrapped = RowBackground is not null
			? new Border {
				Background = RowBackground,
				CornerRadius = RowCornerRadius,
				Padding = RowPadding,
				Child = rowContent
			}
			: rowContent;

		var topLine = MakeInsertLine(VerticalAlignment.Top);
		var bottomLine = MakeInsertLine(VerticalAlignment.Bottom);
		var row = new Grid();
		if (CopyItemCommand is not null || PasteItemCommand is not null) row.ContextMenu = BuildItemMenu(item);
		row.Children.Add(wrapped);
		row.Children.Add(topLine);
		row.Children.Add(bottomLine);

		DragDrop.SetAllowDrop(row, true);
		row.AddHandler(DragDrop.DragOverEvent, (_, e) => OnRowDragOver(row, topLine, bottomLine, e));
		row.AddHandler(DragDrop.DropEvent, (_, e) => OnRowDrop(item, row, e));
		row.AddHandler(DragDrop.DragLeaveEvent, (_, _) => OnRowDragLeave(topLine, bottomLine));

		BindRowVisibility(row, item);

		return row;
	}

	private void UpdateClipboardMenu() {
		ContextMenu = CopyCommand is not null || PasteCommand is not null ? BuildArrayMenu() : null;
		if (m_add != null) m_add.ContextMenu = AppendPasteCommand is not null ? BuildAppendMenu() : null;
	}

	private ContextMenu BuildArrayMenu() {
		var menu = new ContextMenu();
		menu.Items.Add(CommandItem("Copy Array", CopyCommandProperty, null));
		menu.Items.Add(CommandItem("Paste Array", PasteCommandProperty, null));
		AsyncCommandMenu.Attach(menu);
		return menu;
	}

	/**
	 * @param item  Row the menu belongs to
	 * @return Menu with "Copy Element" and "Paste Element"
	 */
	private ContextMenu BuildItemMenu(object item) {
		var menu = new ContextMenu();
		menu.Items.Add(CommandItem("Copy Element", CopyItemCommandProperty, item));
		menu.Items.Add(CommandItem("Paste Element", PasteItemCommandProperty, item));
		AsyncCommandMenu.Attach(menu);
		return menu;
	}

	private ContextMenu BuildAppendMenu() {
		var menu = new ContextMenu();
		menu.Items.Add(CommandItem("Paste", AppendPasteCommandProperty, null));
		AsyncCommandMenu.Attach(menu);
		return menu;
	}

	/**
	 * @brief Makes a menu item bound to the command currently in @p property (a snapshot, not a binding)
	 * @param header     Item text
	 * @param property   Command property to read
	 * @param parameter  CommandParameter
	 * @return The item
	 */
	private MenuItem CommandItem(string header, StyledProperty<ICommand?> property, object? parameter) {
		return new MenuItem {
			Header = header,
			Command = GetValue(property),
			CommandParameter = parameter
		};
	}

	/**
	 * @brief Makes a hidden 2 px red line pinned to the top or bottom of a row
	 * @param side  Top or Bottom
	 * @return The line
	 */
	private static Border MakeInsertLine(VerticalAlignment side) {
		return new Border {
			Height = 2,
			CornerRadius = new CornerRadius(1),
			Background = Brush("Red"),
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = side,
			IsHitTestVisible = false,
			IsVisible = false
		};
	}

	/**
	 * @brief Arms a drag on left press
	 * @param item  Row whose grip was pressed
	 * @param e     Press event, kept for DoDragDropAsync
	 */
	private void OnGripPressed(object item, PointerPressedEventArgs e) {
		if (!CanReorder || Items is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		m_pressItem = item;
		m_pressArgs = e;
		m_pressPoint = e.GetPosition(this);
		e.Handled = true;
	}

	/**
	 * @brief Starts the drag once the pointer passes DragThreshold, then clears the insert line when it ends
	 * @param sender  The grip
	 * @param e       Move event
	 */
	private async void OnGripMoved(object? sender, PointerEventArgs e) {
		if (m_pressItem is null || m_pressArgs is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		var delta = e.GetPosition(this) - m_pressPoint;
		if (delta.X * delta.X + delta.Y * delta.Y < DragThreshold * DragThreshold) return;

		// Disarm before awaiting: DoDragDropAsync runs a nested loop and further PointerMoved events
		// arrive while it's open, which would otherwise start a second drag.
		var item = m_pressItem;
		var args = m_pressArgs;
		m_pressItem = null;
		m_pressArgs = null;

		var data = new DataTransfer();
		data.Add(DataTransferItem.Create(ArrayItemDragData.Format, new ArrayDragRef(this, item)));
		await DragDrop.DoDragDropAsync(args, data, DragDropEffects.Move);
		ClearLine();
	}

	/**
	 * @brief Disarms a pending drag that never passed the threshold
	 * @param sender  The grip
	 * @param e       Release event
	 */
	private void OnGripReleased(object? sender, PointerReleasedEventArgs e) {
		m_pressItem = null;
		m_pressArgs = null;
	}

	/**
	 * @param e  Drag event
	 * @return True if it carries an ArrayDragRef from this same ArrayBox
	 */
	private bool Accepts(DragEventArgs e) {
		return Items != null && e.DataTransfer.TryGetValue(ArrayItemDragData.Format) is { } r && r.Owner == this;
	}

	/**
	 * @brief Shows the top or bottom insert line depending on which half of @p row the pointer is in
	 * @param row         Row under the pointer
	 * @param topLine     Its top line
	 * @param bottomLine  Its bottom line
	 * @param e           Drag event
	 */
	private void OnRowDragOver(Control row, Border topLine, Border bottomLine, DragEventArgs e) {
		if (!Accepts(e)) return;

		e.Handled = true;
		e.DragEffects = DragDropEffects.Move;
		var below = e.GetPosition(row).Y > row.Bounds.Height / 2;
		ShowLine(below ? bottomLine : topLine);
	}

	/**
	 * @brief Hides the insert line if it belongs to the row being left
	 * @param topLine     Row's top line
	 * @param bottomLine  Row's bottom line
	 */
	private void OnRowDragLeave(Border topLine, Border bottomLine) {
		if (ReferenceEquals(m_activeLine, topLine) || ReferenceEquals(m_activeLine, bottomLine)) ClearLine();
	}

	/**
	 * @brief Moves the dragged item above or below @p target with RemoveAt and Insert
	 * @param target  Item the drop landed on
	 * @param row     Its row control
	 * @param e       Drop event
	 */
	private void OnRowDrop(object target, Control row, DragEventArgs e) {
		ClearLine();
		if (Items is not { } list || e.DataTransfer.TryGetValue(ArrayItemDragData.Format) is not { } r ||
		    r.Owner != this) return;
		e.Handled = true;

		var moved = r.Item;
		if (ReferenceEquals(moved, target)) return;

		var from = list.IndexOf(moved);
		var targetIndex = list.IndexOf(target);
		if (from < 0 || targetIndex < 0) return;

		// Work out the insert index against the list as it is now, then fix it up after removal:
		// taking the item out first shifts everything after it down by one, so an insert point past
		// the old slot has to move back one. Clamp in case the list changed under the drag.
		var below = e.GetPosition(row).Y > row.Bounds.Height / 2;
		var insert = below ? targetIndex + 1 : targetIndex;

		list.RemoveAt(from);
		if (from < insert) insert--;
		insert = Math.Clamp(insert, 0, list.Count);
		list.Insert(insert, moved);
	}

	/**
	 * @brief Shows @p line and hides whichever one was showing
	 * @param line  Insert line to show
	 */
	private void ShowLine(Border line) {
		if (ReferenceEquals(m_activeLine, line)) return;
		if (m_activeLine != null) m_activeLine.IsVisible = false;
		line.IsVisible = true;
		m_activeLine = line;
	}

	private void ClearLine() {
		if (m_activeLine != null) m_activeLine.IsVisible = false;
		m_activeLine = null;
	}

	/**
	 * @brief Looks up a brush from EditorColors.axaml by key, Dark variant
	 * @param key  Resource key such as "Bg3"
	 * @return The brush, or null
	 */
	private static IBrush? Brush(string key) {
		if (Application.Current?.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) == true)
			return r as IBrush;
		return null;
	}
}
