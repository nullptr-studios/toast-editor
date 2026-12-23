/**
 * @file ToolGraphs.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Small immediate-mode graphs for tool panels: stacked bar, histogram and line plot
 * @ingroup editor_tools
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;

namespace editor.Tools;

/**
 * @brief One bar split into colored segments, each as wide as its share of Total, with a tooltip per segment
 *
 * The physics profiler uses it for the per-phase frame breakdown. Hovering a
 * segment outlines it and shows `Label`, the value in Unit and its percentage.
 *
 * @code{.xml}
 * <t:StackedBar Segments="{Binding Phases}" Total="{Binding FrameMs}"
 *               Palette="{StaticResource PhaseColors}" Height="14" />
 * @endcode
 *
 * @ingroup editor_tools
 */
public sealed class StackedBar : Control {
	public static readonly StyledProperty<IReadOnlyList<Segment>?> SegmentsProperty = AvaloniaProperty.Register<StackedBar, IReadOnlyList<Segment>?>(nameof(Segments));
	public static readonly StyledProperty<double> TotalProperty = AvaloniaProperty.Register<StackedBar, double>(nameof(Total));
	public static readonly StyledProperty<BrushList?> PaletteProperty = AvaloniaProperty.Register<StackedBar, BrushList?>(nameof(Palette));
	public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<StackedBar, IBrush?>(nameof(Fill));
	public static readonly StyledProperty<IBrush?> HoverBrushProperty = AvaloniaProperty.Register<StackedBar, IBrush?>(nameof(HoverBrush));
	public static readonly StyledProperty<string> UnitProperty = AvaloniaProperty.Register<StackedBar, string>(nameof(Unit), "ms");
	public static readonly StyledProperty<string> ValueFormatProperty = AvaloniaProperty.Register<StackedBar, string>(nameof(ValueFormat), "0.00");

	private int m_hovered = -1;

	static StackedBar() {
		AffectsRender<StackedBar>(SegmentsProperty, TotalProperty, PaletteProperty, FillProperty, HoverBrushProperty);
	}

	public StackedBar() {
		ToolTip.SetShowDelay(this, 0);
		ToolTip.SetPlacement(this, PlacementMode.Pointer);
	}

	public IReadOnlyList<Segment>? Segments { get => GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
	public double Total { get => GetValue(TotalProperty); set => SetValue(TotalProperty, value); }
	public BrushList? Palette { get => GetValue(PaletteProperty); set => SetValue(PaletteProperty, value); }
	public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
	public IBrush? HoverBrush { get => GetValue(HoverBrushProperty); set => SetValue(HoverBrushProperty, value); }
	public string Unit { get => GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
	public string ValueFormat { get => GetValue(ValueFormatProperty); set => SetValue(ValueFormatProperty, value); }

	/**
	 * @brief Lays the segments out in pixels; used by both drawing and hit testing so they always agree
	 * @return (segment index, left x, right x) for each segment at least half a pixel wide
	 */
	private IEnumerable<(int Index, double Left, double Right)> Spans() {
		// Walk left to right, clamp at the right edge and skip slivers under
		// half a pixel; skipped and negative segments take no space.
		var segments = Segments ?? [];
		if (Total <= 0) yield break;
		var unit = Bounds.Width / Total;
		var x = 0.0;
		for (var i = 0; i < segments.Count; i++) {
			var end = Math.Min(x + (Math.Max(segments[i].Value, 0.0) * unit), Bounds.Width);
			if (end - x < 0.5) continue;
			yield return (i, x, end);
			x = end;
		}
	}

	/**
	 * @brief Finds the segment under the pointer and updates the tooltip and outline when it changes
	 * @param e  Pointer event
	 */
	protected override void OnPointerMoved(PointerEventArgs e) {
		base.OnPointerMoved(e);
		var mouse = e.GetPosition(this).X;
		var hit = Spans().Where(s => mouse >= s.Left && mouse < s.Right).Select(s => s.Index).DefaultIfEmpty(-1).First();
		if (hit == m_hovered) return;
		m_hovered = hit;
		if (hit < 0 || Segments is not { } segments) {
			ToolTip.SetTip(this, null);
		} else {
			var segment = segments[hit];
			ToolTip.SetTip(this, $"{segment.Label}\n{Format.F(segment.Value, ValueFormat)} {Unit}  {Format.F(segment.Value / Total * 100.0, "0")}%");
		}

		InvalidateVisual();
	}

	/**
	 * @brief Clears the hover outline and tooltip
	 * @param e  Pointer event
	 */
	protected override void OnPointerExited(PointerEventArgs e) {
		base.OnPointerExited(e);
		m_hovered = -1;
		ToolTip.SetTip(this, null);
		InvalidateVisual();
	}

	/**
	 * @brief Draws the background, then each segment, clipped to a 3 px rounded rectangle
	 * @param context  Drawing context
	 */
	public override void Render(DrawingContext context) {
		var bounds = new RoundedRect(new Rect(Bounds.Size), 3);
		using (context.PushClip(bounds)) {
			context.DrawRectangle(Fill, null, new Rect(Bounds.Size));
			if (Segments is not { } segments) return;
			var hover = HoverBrush is { } brush ? new Pen(brush) : null;
			foreach (var (index, left, right) in Spans()) {
				var rect = new Rect(left, 0, right - left, Bounds.Height);
				context.DrawRectangle(Palette?.At(segments[index].Index) ?? Brushes.Gray, null, rect);
				if (index == m_hovered && hover is not null) context.DrawRectangle(null, hover, rect.Deflate(0.5));
			}
		}
	}
}

/**
 * @brief Bucket counts drawn as bars scaled to the fullest bucket, you bucket the data yourself
 * @ingroup editor_tools
 */
public sealed class Histogram : Control {
	public static readonly StyledProperty<double[]?> ValuesProperty = AvaloniaProperty.Register<Histogram, double[]?>(nameof(Values));
	public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<Histogram, IBrush?>(nameof(Fill));
	public static readonly StyledProperty<IBrush?> BarBrushProperty = AvaloniaProperty.Register<Histogram, IBrush?>(nameof(BarBrush));

	static Histogram() {
		AffectsRender<Histogram>(ValuesProperty, FillProperty, BarBrushProperty);
	}

	public double[]? Values { get => GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
	public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
	public IBrush? BarBrush { get => GetValue(BarBrushProperty); set => SetValue(BarBrushProperty, value); }

	/**
	 * @brief Draws one bar per bucket with a 2 px gap; the scale is the largest count, never below 1
	 * @param context  Drawing context
	 */
	public override void Render(DrawingContext context) {
		context.DrawRectangle(Fill, null, new Rect(Bounds.Size));
		if (Values is not { Length: > 0 } values) return;
		var max = Math.Max(values.Max(), 1.0);
		var slot = Bounds.Width / values.Length;
		for (var i = 0; i < values.Length; i++) {
			var h = values[i] / max * (Bounds.Height - 4);
			context.DrawRectangle(BarBrush, null, new Rect((slot * i) + 2, Bounds.Height - h - 2, Math.Max(slot - 4, 1), h));
		}
	}
}

/**
 * @brief Values over time as one line, with an optional caption on top and the 0/max scale labels on the left
 * @ingroup editor_tools
 */
public sealed class LinePlot : Control {
	public static readonly StyledProperty<double[]?> ValuesProperty = AvaloniaProperty.Register<LinePlot, double[]?>(nameof(Values));
	public static readonly StyledProperty<string?> OverlayProperty = AvaloniaProperty.Register<LinePlot, string?>(nameof(Overlay));
	public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<LinePlot, IBrush?>(nameof(Fill));
	public static readonly StyledProperty<IBrush?> LineBrushProperty = AvaloniaProperty.Register<LinePlot, IBrush?>(nameof(LineBrush));
	public static readonly StyledProperty<IBrush?> TextBrushProperty = AvaloniaProperty.Register<LinePlot, IBrush?>(nameof(TextBrush));
	public static readonly StyledProperty<double> ThicknessProperty = AvaloniaProperty.Register<LinePlot, double>(nameof(Thickness), 1.5);

	static LinePlot() {
		AffectsRender<LinePlot>(ValuesProperty, OverlayProperty, FillProperty, LineBrushProperty, TextBrushProperty, ThicknessProperty);
	}

	public double[]? Values { get => GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
	public string? Overlay { get => GetValue(OverlayProperty); set => SetValue(OverlayProperty, value); }
	public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
	public IBrush? LineBrush { get => GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }
	public IBrush? TextBrush { get => GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
	public double Thickness { get => GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

	/**
	 * @brief Draws the background, the polyline, the caption and the scale labels
	 *
	 * The scale is the largest sample, never below 1, so a flat line of small
	 * values sits near the bottom rather than filling the plot.
	 *
	 * @param context  Drawing context
	 */
	public override void Render(DrawingContext context) {
		context.DrawRectangle(Fill, null, new Rect(Bounds.Size));
		var max = Values is { Length: > 0 } all ? Math.Max(all.Max(), 1.0) : 1.0;
		if (Values is { Length: > 1 } values && LineBrush is { } line) {
			var pen = new Pen(line, Thickness);
			var step = Bounds.Width / (values.Length - 1);
			Point? previous = null;
			for (var i = 0; i < values.Length; i++) {
				var point = new Point(step * i, Bounds.Height - 3 - (values[i] / max * (Bounds.Height - 6)));
				if (previous is { } p) context.DrawLine(pen, p, point);
				previous = point;
			}
		}

		if (Overlay is { Length: > 0 } overlay) {
			var text = new FormattedText(overlay, Format.Inv, FlowDirection.LeftToRight, Typeface.Default, 10, TextBrush);
			context.DrawText(text, new Point((Bounds.Width - text.Width) / 2, 2));
		}

		// the values at the top and bottom of the scale
		Format.Label(context, Format.F(max, "0.##"), 1, Fill, TextBrush);
		Format.Label(context, "0", Bounds.Height - 1, Fill, TextBrush, below: true);
	}
}
