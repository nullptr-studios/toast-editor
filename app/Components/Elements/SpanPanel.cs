/**
 * @file SpanPanel.cs
 * @author Xein
 * @date 07 Nov 2026
 * @brief Fixed-column grid panel where each child can span several columns and rows are packed automatically
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;

namespace editor.Components.Elements;

/**
 * @brief Equal-width columns; children flow left to right, each taking SpanPanel.Span columns, filling gaps first
 *
 * Packing is first fit: a child goes into the first row and column where its span is free, so a
 * narrow item after a wide one can move up into a hole. Row height is the tallest child in that row.
 * Hidden children take no space. The signal connection window uses it to lay out parameter slots,
 * with vectors spanning more columns than scalars.
 *
 * @code{.xml}
 * <ItemsControl ItemsSource="{Binding Parameters}">
 *   <ItemsControl.ItemsPanel>
 *     <ItemsPanelTemplate>
 *       <elements:SpanPanel Columns="3" Spacing="8" />
 *     </ItemsPanelTemplate>
 *   </ItemsControl.ItemsPanel>
 * </ItemsControl>
 * <!-- with a style setting elements:SpanPanel.Span="{Binding ColumnSpan}" on the item containers -->
 * @endcode
 * @ingroup editor_components
 */
public sealed class SpanPanel : Panel {
	public static readonly StyledProperty<int> ColumnsProperty =
		AvaloniaProperty.Register<SpanPanel, int>(nameof(Columns), 3);

	public static readonly StyledProperty<double> SpacingProperty =
		AvaloniaProperty.Register<SpanPanel, double>(nameof(Spacing), 8);

	public static readonly AttachedProperty<int> SpanProperty =
		AvaloniaProperty.RegisterAttached<SpanPanel, Control, int>("Span", 1);

	static SpanPanel() {
		AffectsMeasure<SpanPanel>(ColumnsProperty, SpacingProperty);
		SpanProperty.Changed.AddClassHandler<Control>((c, _) => (c.Parent as Panel)?.InvalidateMeasure());
	}

	public int Columns {
		get => GetValue(ColumnsProperty);
		set => SetValue(ColumnsProperty, value);
	}

	public double Spacing {
		get => GetValue(SpacingProperty);
		set => SetValue(SpacingProperty, value);
	}

	/**
	 * @param control  A child
	 * @return Its span
	 */
	public static int GetSpan(Control control) => control.GetValue(SpanProperty);

	/**
	 * @param control  A child
	 * @param value    Columns to span
	 */
	public static void SetSpan(Control control, int value) => control.SetValue(SpanProperty, value);

	private readonly List<(Control Child, int Row, int Column, int Span)> m_placed = [];

	/**
	 * @param width  Panel width
	 * @return Width of one column after gaps; 0 when unbounded
	 */
	private double CellWidth(double width) {
		var columns = Math.Max(1, Columns);
		return double.IsInfinity(width) ? 0 : Math.Max(0, (width - (columns - 1) * Spacing) / columns);
	}

	private void Place() {
		m_placed.Clear();
		var columns = Math.Max(1, Columns);
		// Occupancy grid, grown one row at a time. For each child, scan rows top-down and columns
		// left to right for the first run of `span` free cells; a new empty row always fits, so the
		// loop ends. Earlier rows with holes are reconsidered for every child, which is what lets
		// small items backfill.
		var used = new List<bool[]>();
		foreach (var child in Children) {
			if (!child.IsVisible) continue;
			var span = Math.Clamp(GetSpan(child), 1, columns);
			var placed = false;
			for (var row = 0; !placed; row++) {
				if (row == used.Count) used.Add(new bool[columns]);
				for (var column = 0; column + span <= columns && !placed; column++) {
					var free = true;
					for (var i = column; i < column + span; i++) free &= !used[row][i];
					if (!free) continue;
					for (var i = column; i < column + span; i++) used[row][i] = true;
					m_placed.Add((child, row, column, span));
					placed = true;
				}
			}
		}
	}

	private double[] RowHeights() {
		var rows = 0;
		foreach (var p in m_placed) rows = Math.Max(rows, p.Row + 1);
		var heights = new double[rows];
		foreach (var p in m_placed) heights[p.Row] = Math.Max(heights[p.Row], p.Child.DesiredSize.Height);
		return heights;
	}

	/**
	 * @brief Packs, measures each child at its spanned width, and sums row heights
	 * @param available  Space offered
	 * @return Full width by the summed height
	 */
	protected override Size MeasureOverride(Size available) {
		Place();
		var cell = CellWidth(available.Width);
		foreach (var p in m_placed)
			p.Child.Measure(new Size(cell * p.Span + (p.Span - 1) * Spacing, double.PositiveInfinity));
		var heights = RowHeights();
		var total = 0.0;
		foreach (var h in heights) total += h;
		if (heights.Length > 1) total += (heights.Length - 1) * Spacing;
		return new Size(double.IsInfinity(available.Width) ? 0 : available.Width, total);
	}

	/**
	 * @brief Places children on the grid computed in measure; each fills its row's height
	 * @param finalSize  Final size
	 * @return @p finalSize
	 */
	protected override Size ArrangeOverride(Size finalSize) {
		var cell = CellWidth(finalSize.Width);
		var heights = RowHeights();
		var tops = new double[heights.Length];
		var y = 0.0;
		for (var i = 0; i < heights.Length; i++) {
			tops[i] = y;
			y += heights[i] + Spacing;
		}
		foreach (var p in m_placed) {
			var width = cell * p.Span + (p.Span - 1) * Spacing;
			p.Child.Arrange(new Rect(p.Column * (cell + Spacing), tops[p.Row], width, heights[p.Row]));
		}
		return finalSize;
	}
}
