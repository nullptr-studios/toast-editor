/**
 * @file HierarchyConnectorLayer.cs
 * @author Xein
 * @date 26 Jun 2026
 * @brief Draws the hierarchy's selection boxes, tree connector lines, hover outline and drop line
 * @ingroup editor_workspace
 */

using System.Linq;
using System.Collections.Generic;
using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace editor.Workspace;

// You dont even know how much this took -x
/**
 * @brief What the connector layer needs to know about a visible hierarchy row
 * @ingroup editor_workspace
 */
public interface IHierarchyRow {
	int Depth { get; }
	double VisualHeight { get; set; }
}

/**
 * @brief A control behind the hierarchy's flattened rows that paints everything that isn't row content
 *
 * The hierarchy is a flat list of visible rows with a depth each; this layer turns that back into a tree
 * picture:
 * - selected nodes get a rounded `Bg3` box covering them and all their descendants (touching or nested
 *   selections merge into one box), with `Bg4` connector lines to each child;
 * - the primary selection gets a thicker line back up to the root through its ancestors;
 * - the hovered node gets a `Bg4` outline around its subtree;
 * - during a drag-reorder, a red line with a small circle marks the insertion point and depth.
 *
 * Row geometry is cached in a prefix-sum array, refreshed by RefreshGeometry() whenever row heights change.
 * @mainthread
 * @ingroup editor_workspace
 */
public sealed class HierarchyConnectorLayer : Control {
	public const double RowHeight = 26;
	public const double IndentStep = 20;
	public const double LeftPad = 10; // left inset of the whole tree
	public const double SwatchHalf = 8;

	private const double BoxLeftPad = 6;
	private const double BoxRightPad = 8;
	private const double BoxCorner = 8;
	private const double AncestorWidth = 3;
	private const double DescendantWidth = 2;
	private const double DropLineWidth = 2;
	private const double DropDotRadius = 3.5;
	private int m_dropLineDepth;
	private int m_dropLineIndex = -1; // row boundary to draw the insertion line at; -1 = none

	private IReadOnlyList<IHierarchyRow> m_rows = [];
	private int m_selectedIndex = -1;
	private IReadOnlyList<int> m_extraSelected = [];
	private int m_hoveredIndex = -1;
	private double[] m_offsets = [0];

	public int HoveredIndex {
		get => m_hoveredIndex;
		set { if (m_hoveredIndex == value) return; m_hoveredIndex = value; InvalidateVisual(); }
	}

	public void RefreshGeometry() {
		m_offsets = new double[m_rows.Count + 1];
		for (var i = 0; i < m_rows.Count; i++) m_offsets[i + 1] = m_offsets[i] + m_rows[i].VisualHeight;
		InvalidateMeasure(); InvalidateVisual();
	}

	/**
	 * @brief Top of a row in local pixels; clamped, so `Rows.Count` gives the bottom of the last row
	 * @param index Row index
	 * @return Y offset
	 */
	public double GetRowTop(int index) => m_offsets[Math.Clamp(index, 0, m_offsets.Length - 1)];

	/**
	 * @brief Finds the row under a y position (linear scan)
	 * @param y Local y
	 * @return Row index, or -1 below the last row
	 */
	public int GetRowAt(double y) {
		for (var i = 0; i < m_rows.Count; i++) if (y >= m_offsets[i] && y < m_offsets[i + 1]) return i;
		return -1;
	}

	public IReadOnlyList<IHierarchyRow> Rows {
		get => m_rows;
		set {
			m_rows = value;
			RefreshGeometry();
		}
	}

	// the other nodes of a multi selection, drawn like the primary one
	public IReadOnlyList<int> ExtraSelected {
		get => m_extraSelected;
		set {
			m_extraSelected = value;
			InvalidateVisual();
		}
	}

	public int SelectedIndex {
		get => m_selectedIndex;
		set {
			if (m_selectedIndex == value) return;
			m_selectedIndex = value;
			InvalidateVisual();
		}
	}

	// reorder insertion line
	/**
	 * @brief Shows or moves the reorder insertion line
	 * @param index Row boundary (line drawn at the top of this row), or -1 to hide
	 * @param depth Depth the dropped node would get
	 */
	public void SetDropLine(int index, int depth) {
		if (m_dropLineIndex == index && m_dropLineDepth == depth) return;
		m_dropLineIndex = index;
		m_dropLineDepth = depth;
		InvalidateVisual();
	}

	/**
	 * @brief Total row height; width 0 so the grid cell stretches it
	 * @param availableSize Ignored
	 * @return Desired size
	 */
	protected override Size MeasureOverride(Size availableSize) {
		return new Size(0, m_offsets[^1]);
		// width 0 = stretches to the grid cell
	}

	/**
	 * @brief Left edge of row content at a depth
	 * @param depth Depth
	 * @return X
	 */
	private static double ContentX(int depth) {
		return LeftPad + depth * IndentStep;
	}

	/**
	 * @brief X of the vertical connector ("spine") under a node's icon
	 * @param depth Node depth
	 * @return X
	 */
	private static double CenterX(int depth) {
		return ContentX(depth) + SwatchHalf;
	}

	/**
	 * @brief Vertical center of a row
	 * @param index Row
	 * @return Y
	 */
	private double CenterY(int index) {
		return GetRowTop(index) + m_rows[index].VisualHeight / 2;
	}

	/**
	 * @brief Paints selection, drop line, then the hover outline on top
	 * @param ctx Drawing context
	 */
	public override void Render(DrawingContext ctx) {
		DrawSelection(ctx);
		DrawDropLine(ctx);
		// hover outline spans the hovered node and every row below it that's deeper (its visible subtree)
		if (m_hoveredIndex >= 0 && m_hoveredIndex < m_rows.Count) {
			var last = m_hoveredIndex;
			while (last + 1 < m_rows.Count && m_rows[last + 1].Depth > m_rows[m_hoveredIndex].Depth) last++;
			var x = ContentX(m_rows[m_hoveredIndex].Depth) - BoxLeftPad;
			var rect = new Rect(x, GetRowTop(m_hoveredIndex), Math.Max(0, Bounds.Width - x - BoxRightPad), GetRowTop(last + 1) - GetRowTop(m_hoveredIndex));
			if (rect.Width > 2 && rect.Height > 2)
				ctx.DrawRectangle(null, new Pen(Resolve("Bg4", "#383637"), 2), new RoundedRect(rect.Deflate(1), 8));
		}
	}

	/**
	 * @brief Draws selection boxes, descendant connectors and the primary selection's ancestor path
	 * @param ctx Drawing context
	 */
	private void DrawSelection(DrawingContext ctx) {
		var selected = m_extraSelected.Append(m_selectedIndex)
			.Where(i => i >= 0 && i < m_rows.Count).Distinct().Order().ToList();
		if (selected.Count == 0) return;

		var bg3 = Resolve("Bg3", "#2b2a2a");
		var bg4 = Resolve("Bg4", "#383637");

		// touching or nested selections share one box
		var boxes = new List<(int First, int Last, int Depth)>();
		foreach (var index in selected) {
			var last = LastDescendant(index);
			var depth = m_rows[index].Depth;
			if (boxes.Count > 0 && index <= boxes[^1].Last + 1)
				boxes[^1] = (boxes[^1].First, Math.Max(boxes[^1].Last, last), Math.Min(boxes[^1].Depth, depth));
			else
				boxes.Add((index, last, depth));
		}

		foreach (var (first, last, depth) in boxes) {
			var x = ContentX(depth) - BoxLeftPad;
			var box = new Rect(x, GetRowTop(first), Bounds.Width - x - BoxRightPad, GetRowTop(last + 1) - GetRowTop(first));
			ctx.DrawRectangle(bg3, null, new RoundedRect(box, BoxCorner));
		}

		// descendant connectors
		var descPen = new Pen(bg4, DescendantWidth) {
			LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
		};
		foreach (var index in selected) {
			var last = LastDescendant(index);
			for (var p = index; p <= last; p++)
				DrawChildConnectors(ctx, descPen, p, last);
		}

		// -ancestor path
		if (m_selectedIndex < 0 || m_selectedIndex >= m_rows.Count) return;
		var ancPen = new Pen(bg3, AncestorWidth) {
			LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
		};
		var child = m_selectedIndex;
		while (m_rows[child].Depth > 0) {
			var parent = ParentIndex(child);
			DrawElbow(ctx, ancPen, parent, child);
			child = parent;
		}
	}

	/**
	 * @brief Last visible row in a node's subtree (the run of deeper rows after it)
	 * @param index Node row
	 * @return Index of the last descendant, or @p index itself
	 */
	private int LastDescendant(int index) {
		var last = index;
		for (var i = index + 1; i < m_rows.Count && m_rows[i].Depth > m_rows[index].Depth; i++) last = i;
		return last;
	}

	/**
	 * @brief Draws the red insertion line with its circle at the drop depth
	 * @param ctx Drawing context
	 */
	private void DrawDropLine(DrawingContext ctx) {
		if (m_dropLineIndex < 0) return;

		var red = Resolve("Red", "#ff1659");
		var y = GetRowTop(m_dropLineIndex);
		var x0 = ContentX(m_dropLineDepth);

		var pen = new Pen(red, DropLineWidth) { LineCap = PenLineCap.Round };
		ctx.DrawLine(pen, new Point(x0 + DropDotRadius * 2, y), new Point(Bounds.Width - BoxRightPad, y));
		ctx.DrawEllipse(null, new Pen(red, DropLineWidth), new Point(x0 + DropDotRadius, y), DropDotRadius,
			DropDotRadius);
	}

	/**
	 * @brief Draws a horizontal tick to each direct child and one vertical spine down to the last child
	 * @param ctx    Drawing context
	 * @param pen    Line pen
	 * @param parent Parent row
	 * @param limit  Last row to look at
	 */
	private void DrawChildConnectors(DrawingContext ctx, Pen pen, int parent, int limit) {
		var pd = m_rows[parent].Depth;
		var spineX = CenterX(pd);

		var lastChild = -1;
		for (var j = parent + 1; j <= limit && m_rows[j].Depth > pd; j++) {
			if (m_rows[j].Depth != pd + 1) continue; // direct children only
			var cy = CenterY(j);
			ctx.DrawLine(pen, new Point(spineX, cy), new Point(ContentX(pd + 1), cy));
			lastChild = j;
		}

		if (lastChild >= 0)
			ctx.DrawLine(pen, new Point(spineX, CenterY(parent)), new Point(spineX, CenterY(lastChild)));
	}

	/**
	 * @brief Draws an L from a parent's spine down and across to one child
	 * @param ctx    Drawing context
	 * @param pen    Line pen
	 * @param parent Parent row
	 * @param child  Child row
	 */
	private void DrawElbow(DrawingContext ctx, Pen pen, int parent, int child) {
		var spineX = CenterX(m_rows[parent].Depth);
		var cy = CenterY(child);
		ctx.DrawLine(pen, new Point(spineX, CenterY(parent)), new Point(spineX, cy));
		ctx.DrawLine(pen, new Point(spineX, cy), new Point(ContentX(m_rows[child].Depth), cy));
	}

	/**
	 * @brief Parent row: the nearest row above with depth one less
	 * @param index Row
	 * @return Parent row, or 0 if none is found
	 */
	private int ParentIndex(int index) {
		var d = m_rows[index].Depth;
		for (var i = index - 1; i >= 0; i--)
			if (m_rows[i].Depth == d - 1)
				return i;
		return 0;
	}

	/**
	 * @brief Theme brush lookup with a fallback color
	 * @param key      Resource key
	 * @param fallback Hex color
	 * @return The brush
	 */
	private IBrush Resolve(string key, string fallback) {
		if (Application.Current is { } app &&
		    app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush brush)
			return brush;
		return new SolidColorBrush(Color.Parse(fallback));
	}
}
