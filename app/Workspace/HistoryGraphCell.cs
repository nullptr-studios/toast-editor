/**
 * @file HistoryGraphCell.cs
 * @author Xein
 * @date 04 Aug 2026
 * @brief Draws one row's slice of the History panel's branch graph
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace editor.Workspace;

/**
 * @brief The graph column of a history row: pass-through lines, the row's dot and the curves to its parents
 *
 * Each row draws only its own 26 px band, from the lane lists HistoryViewModel::BuildGraphLanes() worked
 * out. Lines on the current branch are red (`Red` theme brush), others muted (`TextMuted`); the current
 * revision gets a thicker, larger dot.
 * @ingroup editor_workspace
 */
public sealed class HistoryGraphCell : Control {
	public const double LaneWidth = 14;
	public const double RowHeight = 26;
	private const double Pad = 9;

	public static readonly StyledProperty<HistoryRowViewModel?> RowProperty =
		AvaloniaProperty.Register<HistoryGraphCell, HistoryRowViewModel?>(nameof(Row));

	static HistoryGraphCell() {
		AffectsMeasure<HistoryGraphCell>(RowProperty);
		AffectsRender<HistoryGraphCell>(RowProperty);
	}

	public HistoryRowViewModel? Row {
		get => GetValue(RowProperty);
		set => SetValue(RowProperty, value);
	}

	/**
	 * @brief Wide enough for the graph's widest lane count, one row high
	 * @param availableSize Ignored
	 * @return Desired size
	 */
	protected override Size MeasureOverride(Size availableSize) {
		return new Size(Pad * 2 + Math.Max(1, Row?.GraphLaneCount ?? 1) * LaneWidth, RowHeight);
	}

	/**
	 * @brief Center x of a lane
	 * @param lane Lane index
	 * @return X in local pixels
	 */
	private static double X(int lane) {
		return Pad + lane * LaneWidth + LaneWidth / 2;
	}

	/**
	 * @brief Draws pass-through lanes, the line into the dot, the curves to the parents, then the dot
	 * @param context Drawing context
	 */
	public override void Render(DrawingContext context) {
		if (Row is not { } row) return;
		var red = Resolve("Red", "#ff1659");
		var muted = Resolve("TextMuted", "#888888");
		var middle = Bounds.Height / 2;

		// lanes that pass by this row: connect each from its top position to wherever it sits at the bottom
		// (lanes shift left when this row's own lane closes). Only red below the current revision, so redo
		// territory reads as "not where you are"
		for (var i = 0; i < row.TopLanes.Count; i++) {
			var id = row.TopLanes[i];
			if (id == row.Id) continue;
			var bottomLane = IndexOf(row.BottomLanes, id);
			if (bottomLane < 0) continue;
			var active = !row.IsAboveCurrent && row.ActiveLineage.Contains(id);
			DrawCurve(context, PenFor(active ? red : muted),
				new Point(X(i), row.HasRowAbove ? 0 : middle),
				new Point(X(bottomLane), row.HasRowBelow ? Bounds.Height : middle));
		}

		// the line coming down into this row's dot from its newer child
		if (row.HasRowAbove) {
			var activeTop = row.IsOnCurrentBranch && !row.IsCurrent;
			DrawCurve(context, PenFor(activeTop ? red : muted),
				new Point(X(row.Lane), 0), new Point(X(row.Lane), middle));
		}

		// one curve per parent from the dot down to the parent's lane; only the first parent can be red,
		// since the current branch follows first parents
		if (row.HasRowBelow)
			for (var parentIndex = 0; parentIndex < row.Parents.Count; parentIndex++) {
				var parent = row.Parents[parentIndex];
				var bottomLane = IndexOf(row.BottomLanes, parent);
				if (bottomLane < 0) continue;
				var active = row.IsOnCurrentBranch && parentIndex == 0 && row.ActiveLineage.Contains(parent);
				DrawCurve(context, PenFor(active ? red : muted),
					new Point(X(row.Lane), middle), new Point(X(bottomLane), Bounds.Height));
			}

		var brush = row.IsOnCurrentBranch ? red : muted;
		context.DrawEllipse(brush, new Pen(brush, row.IsCurrent ? 3 : 1.5),
			new Point(X(row.Lane), middle), row.IsCurrent ? 5 : 4, row.IsCurrent ? 5 : 4);
	}

	/**
	 * @brief Draws a vertical S-curve between two points; a straight line when they share an x
	 * @param context Drawing context
	 * @param pen     Pen to use
	 * @param start   Upper point
	 * @param end     Lower point
	 */
	private static void DrawCurve(DrawingContext context, Pen pen, Point start, Point end) {
		if (start == end) return;
		var geometry = new StreamGeometry();
		using (var path = geometry.Open()) {
			path.BeginFigure(start, false);
			var bend = Math.Max(4, Math.Abs(end.Y - start.Y) * 0.58);
			path.CubicBezierTo(
				new Point(start.X, start.Y + bend),
				new Point(end.X, end.Y - bend),
				end);
			path.EndFigure(false);
		}

		context.DrawGeometry(null, pen, geometry);
	}

	/**
	 * @brief Finds a revision's lane
	 * @param lanes Lane list
	 * @param id    Revision id
	 * @return Index, or -1
	 */
	private static int IndexOf(IReadOnlyList<ulong> lanes, ulong id) {
		for (var i = 0; i < lanes.Count; i++)
			if (lanes[i] == id)
				return i;
		return -1;
	}

	/**
	 * @brief 2 px round-capped pen
	 * @param brush Line color
	 * @return The pen
	 */
	private static Pen PenFor(IBrush brush) {
		return new Pen(brush, 2) {
			LineCap = PenLineCap.Round,
			LineJoin = PenLineJoin.Round
		};
	}

	/**
	 * @brief Looks up a theme brush, with a hard-coded color if the theme doesn't have it
	 * @param key      Resource key
	 * @param fallback Hex color
	 * @return The brush
	 */
	private static IBrush Resolve(string key, string fallback) {
		if (Application.Current is { } app &&
		    app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush brush)
			return brush;
		return new SolidColorBrush(Color.Parse(fallback));
	}
}
