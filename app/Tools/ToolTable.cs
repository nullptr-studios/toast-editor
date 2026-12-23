/**
 * @file ToolTable.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Sortable, virtualized table control for tool panels, with columns declared in XAML
 * @ingroup editor_tools
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Metadata;

namespace editor.Tools;

/**
 * @brief Optional interface for table row items: clickable, shown as selected, or marked to stand out
 *
 * Every member has a default, so implement only what you need.
 *
 * @ingroup editor_tools
 */
public interface ITableRow {
	bool Selected => false;
	bool Marked => false;
	void Click() { }
}

/**
 * @brief Non-generic view of a SortState, which is what Table binds to
 * @ingroup editor_tools
 */
public interface ISortState {
	string? Column { get; }
	bool Ascending { get; }
	/**
	 * @brief Handles a header click
	 * @param column  Sort key of the clicked header
	 */
	void Toggle(string column);
	event Action? Changed;
}

/**
 * @brief Which column a table is sorted by, a click on its header flips it; a click on another column sorts by that one
 *
 * @code
 * IslandSort = new SortState<IslandRow>("Cost", new() {
 *     ["Bodies"] = (r => r.Raw[PerfSnapshot.IBodies], true),
 *     ["Cost"] = (IslandCost, true),
 * });
 * Islands = IslandSort.Apply(rows);
 * @endcode
 *
 * @tparam T  Row type
 * @ingroup editor_tools
 */
public sealed class SortState<T> : ISortState {
	private readonly Dictionary<string, (Func<T, double> Key, bool DescendingFirst)> m_columns;
	private readonly bool m_canUnsort;

	/**
	 * @brief Makes a sort state
	 *
	 * With no starting column the rows keep their own order until a header is
	 * clicked, and a third click on the same header goes back to it.
	 *
	 * @param column   Starting sort key, or null
	 * @param columns  Sort keys by name, with a numeric key and whether the first click sorts descending
	 */
	public SortState(string? column, Dictionary<string, (Func<T, double> Key, bool DescendingFirst)> columns) {
		m_columns = columns;
		m_canUnsort = column is null;
		Column = column;
		Ascending = column is not null && !columns[column].DescendingFirst;
	}

	public string? Column { get; private set; }
	public bool Ascending { get; private set; }

	public event Action? Changed;

	/**
	 * @brief Moves to the next sort state for a header click
	 * @param column  Sort key; unknown keys are ignored
	 */
	public void Toggle(string column) {
		// Cycle: new column -> its preferred direction -> the other direction
		// -> (only if we started unsorted) back to no sort -> preferred again.
		if (!m_columns.TryGetValue(column, out var entry)) return;
		if (Column != column) {
			Column = column;
			Ascending = !entry.DescendingFirst;
		} else if (m_canUnsort && Ascending == entry.DescendingFirst) {
			Column = null;
		} else {
			Ascending = !Ascending;
		}

		Changed?.Invoke();
	}

	/**
	 * @brief Sorts rows by the current state; the sort is stable, so equal keys keep their order
	 * @param items  Rows
	 * @return A new sorted list
	 */
	public List<T> Apply(IEnumerable<T> items) {
		if (Column is null) return items.ToList();
		var key = m_columns[Column].Key;
		return (Ascending ? items.OrderBy(key) : items.OrderByDescending(key)).ToList();
	}
}

/**
 * @brief One column of a Table, its bindings are evaluated against each row item (compiled bindings get the row type from Table.ItemsSource)
 * @ingroup editor_tools
 */
public sealed class Column : StyledElement {
	public static readonly StyledProperty<string> HeaderProperty = AvaloniaProperty.Register<Column, string>(nameof(Header), "");
	public static readonly StyledProperty<double> WidthProperty = AvaloniaProperty.Register<Column, double>(nameof(Width), double.NaN);
	public static readonly StyledProperty<string?> SortProperty = AvaloniaProperty.Register<Column, string?>(nameof(Sort));
	public static readonly StyledProperty<bool> IsVisibleProperty = AvaloniaProperty.Register<Column, bool>(nameof(IsVisible), true);

	public string Header { get => GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }

	public double Width { get => GetValue(WidthProperty); set => SetValue(WidthProperty, value); }

	public string? Sort { get => GetValue(SortProperty); set => SetValue(SortProperty, value); }

	public bool IsVisible { get => GetValue(IsVisibleProperty); set => SetValue(IsVisibleProperty, value); }

	[AssignBinding]
	[InheritDataTypeFromItems(nameof(Table.ItemsSource), AncestorType = typeof(Table))]
	public BindingBase? Text { get; set; }

	[AssignBinding]
	[InheritDataTypeFromItems(nameof(Table.ItemsSource), AncestorType = typeof(Table))]
	public BindingBase? Content { get; set; }

	[AssignBinding]
	[InheritDataTypeFromItems(nameof(Table.ItemsSource), AncestorType = typeof(Table))]
	public BindingBase? Level { get; set; }

	[AssignBinding]
	[InheritDataTypeFromItems(nameof(Table.ItemsSource), AncestorType = typeof(Table))]
	public BindingBase? Swatch { get; set; }

	[AssignBinding]
	[InheritDataTypeFromItems(nameof(Table.ItemsSource), AncestorType = typeof(Table))]
	public BindingBase? Tip { get; set; }
}

/**
 * @brief Rows under a header, sortable by clicking the header when the table has a SortState
 *
 * Columns line up through shared size groups unique to each table, so header
 * and cells agree without a DataGrid. Rows are virtualized. The table
 * doesn't sort anything itself: it shows arrows and calls ISortState.Toggle,
 * and the view model re-sorts its rows on Changed.
 *
 * @code{.xml}
 * <t:Table ItemsSource="{Binding Islands}" SortState="{Binding IslandSort}" BodyHeight="220">
 *     <t:Column Header="#" Text="{Binding Index}" Swatch="{Binding Color}" />
 *     <t:Column Header="Bodies" Sort="Bodies" Text="{Binding Bodies}" />
 * </t:Table>
 * @endcode
 *
 * @ingroup editor_tools
 */
public sealed class Table : Control {
	public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty = AvaloniaProperty.Register<Table, IEnumerable?>(nameof(ItemsSource));
	public static readonly StyledProperty<ISortState?> SortStateProperty = AvaloniaProperty.Register<Table, ISortState?>(nameof(SortState));
	public static readonly StyledProperty<double> BodyHeightProperty = AvaloniaProperty.Register<Table, double>(nameof(BodyHeight), double.NaN);

	private readonly Grid m_head = new();
	private readonly ItemsControl m_rows = new();
	private readonly ScrollViewer m_body;
	private readonly ScrollViewer m_root;
	private readonly List<TextBlock> m_arrows = [];
	private readonly string m_scope = $"t{Guid.NewGuid():N}";

	public Table() {
		m_rows.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
		m_rows.ItemTemplate = new FuncDataTemplate<object>((_, _) => MakeRow(), supportsRecycling: true);
		m_body = new ScrollViewer { Content = m_rows };
		var dock = new DockPanel();
		var head = new Border { Child = m_head, Classes = { "tablehead" } };
		DockPanel.SetDock(head, Avalonia.Controls.Dock.Top);
		dock.Children.Add(head);
		dock.Children.Add(m_body);
		var frame = new Border { Child = dock, Classes = { "table" } };
		Grid.SetIsSharedSizeScope(frame, true);
		// wide tables scroll sideways, the body scrolls down on its own
		m_root = new ScrollViewer { Content = frame, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
		VisualChildren.Add(m_root);
		LogicalChildren.Add(m_root);
		Columns.CollectionChanged += (_, _) => Rebuild();
	}

	public IEnumerable? ItemsSource { get => GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }

	public ISortState? SortState { get => GetValue(SortStateProperty); set => SetValue(SortStateProperty, value); }

	public double BodyHeight { get => GetValue(BodyHeightProperty); set => SetValue(BodyHeightProperty, value); }

	[Content]
	public AvaloniaList<Column> Columns { get; } = [];

	/**
	 * @brief Forwards ItemsSource and BodyHeight to the inner controls and rewires the sort state
	 * @param change  Property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == ItemsSourceProperty) {
			m_rows.ItemsSource = ItemsSource;
		} else if (change.Property == BodyHeightProperty) {
			m_body.Height = BodyHeight;
		} else if (change.Property == SortStateProperty) {
			if (change.OldValue is ISortState old) old.Changed -= UpdateArrows;
			if (change.NewValue is ISortState now) now.Changed += UpdateArrows;
			Rebuild();
		}
	}

	/**
	 * @brief Shared size group name of a column
	 * @param index  Column index
	 * @return E.g. `t3f9...c2`
	 */
	private string Group(int index) => $"{m_scope}c{index}";

	private void Rebuild() {
		// Columns join the logical tree so their bindings resolve resources and
		// data context like any child. Then the header is rebuilt from scratch:
		// a sort button with an arrow for sortable columns, a plain label for
		// the rest, each in the column's shared size group.
		foreach (var column in Columns.Where(c => !LogicalChildren.Contains(c))) LogicalChildren.Add(column);
		m_head.ColumnDefinitions.Clear();
		m_head.Children.Clear();
		m_arrows.Clear();
		for (var i = 0; i < Columns.Count; i++) {
			var column = Columns[i];
			m_head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = Group(i) });
			var title = new TextBlock { Text = column.Header, Classes = { "head" } };
			Control cell;
			if (column.Sort is { } key && SortState is { } sort) {
				var arrow = new TextBlock { Classes = { "arrow" }, Tag = key };
				m_arrows.Add(arrow);
				var button = new Button { Classes = { "sort" }, Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { title, arrow } } };
				button.Click += (_, _) => sort.Toggle(key);
				cell = button;
			} else {
				cell = new Border { Padding = new Thickness(6, 4), Child = title };
			}

			if (!double.IsNaN(column.Width)) cell.Width = column.Width;
			cell.Bind(IsVisibleProperty, column.GetObservable(Column.IsVisibleProperty));
			Grid.SetColumn(cell, i);
			m_head.Children.Add(cell);
		}

		UpdateArrows();
		// rows already shown were made for the old columns
		m_rows.ItemsSource = null;
		m_rows.ItemsSource = ItemsSource;
	}

	private void UpdateArrows() {
		foreach (var arrow in m_arrows) arrow.Text = SortState is { } sort && sort.Column == (string?)arrow.Tag ? sort.Ascending ? "▲" : "▼" : "";
	}

	/**
	 * @brief Builds one row container; it's recycled, so state follows DataContext changes
	 * @return The row
	 */
	private Control MakeRow() {
		var grid = new Grid();
		for (var i = 0; i < Columns.Count; i++) {
			var column = Columns[i];
			grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = Group(i) });
			var cell = MakeCell(column);
			cell.Bind(IsVisibleProperty, column.GetObservable(Column.IsVisibleProperty));
			Grid.SetColumn(cell, i);
			grid.Children.Add(cell);
		}

		var row = new Border { Child = grid, Classes = { "row" } };
		row.DataContextChanged += (_, _) => {
			var state = row.DataContext as ITableRow;
			row.Classes.Set("selected", state?.Selected == true);
			row.Classes.Set("marked", state?.Marked == true);
		};
		// on press like a list row, the rows are rebuilt between a press and its release
		row.PointerPressed += (_, e) => {
			if (row.DataContext is ITableRow state && e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) state.Click();
		};
		return row;
	}

	/**
	 * @brief Builds one cell: a ContentControl for Content, otherwise a LevelText, wrapped with a swatch and tooltip when the column has them
	 * @param column  Column
	 * @return The cell
	 */
	private static Control MakeCell(Column column) {
		Control value;
		if (column.Content is { } content) {
			var presenter = new ContentControl();
			presenter.Bind(ContentControl.ContentProperty, content);
			value = presenter;
		} else {
			var text = new LevelText();
			if (column.Text is { } binding) text.Bind(TextBlock.TextProperty, binding);
			if (column.Level is { } level) text.Bind(LevelText.LevelProperty, level);
			value = text;
		}

		if (column.Swatch is null && column.Tip is null) return value;
		var named = new StackPanel { Classes = { "named" } };
		if (column.Swatch is { } swatch) {
			var square = new Border { Classes = { "swatch" } };
			square.Bind(Border.BackgroundProperty, swatch);
			named.Children.Add(square);
		}

		named.Children.Add(value);
		if (column.Tip is { } tip) named.Bind(ToolTip.TipProperty, tip);
		return named;
	}
}
