/**
 * @file ScrollMarkerOverlay.cs
 * @author Xein
 * @date 28 Jul 2026
 * @brief Colored ticks drawn over the log list's scrollbar where warnings and errors are
 * @ingroup editor_logs
 */

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace editor.Logger;

/**
 * @brief One tick on the scrollbar
 * @param DisplayIndex  Row index in the newest-first list
 * @param ColorKey      Theme brush key: `Orange` for warnings, `Red` for errors
 * @return Positional record (doxygen reads it as a constructor)
 * @ingroup editor_logs
 */
public readonly record struct ScrollMarker(int DisplayIndex, string ColorKey);

/**
 * @brief Transparent control laid over the log ListBox that paints a 16x4 px tick per marker
 *
 * Ticks are placed where the scrollbar thumb would sit if that row were at
 * the top of the view, so clicking the thumb onto a tick brings the row into
 * view. That math assumes every row is exactly 24 px tall (RowHeight); if
 * the row template changes height, the ticks drift.
 *
 * @ingroup editor_logs
 */
public sealed class ScrollMarkerOverlay : Control {
	private const double MarkerWidth = 16;
	private const double MarkerHeight = 4;
	private const double MarkerCornerRadius = 2;
	private const double RowHeight = 24;

	public static readonly StyledProperty<IReadOnlyList<ScrollMarker>?> MarkersProperty =
		AvaloniaProperty.Register<ScrollMarkerOverlay, IReadOnlyList<ScrollMarker>?>(nameof(Markers));

	public static readonly StyledProperty<int> TotalCountProperty =
		AvaloniaProperty.Register<ScrollMarkerOverlay, int>(nameof(TotalCount));

	static ScrollMarkerOverlay() {
		AffectsRender<ScrollMarkerOverlay>(MarkersProperty, TotalCountProperty);
	}

	public IReadOnlyList<ScrollMarker>? Markers {
		get => GetValue(MarkersProperty);
		set => SetValue(MarkersProperty, value);
	}

	public int TotalCount {
		get => GetValue(TotalCountProperty);
		set => SetValue(TotalCountProperty, value);
	}

	/**
	 * @brief Paints the ticks
	 * @param context  Drawing context
	 */
	public override void Render(DrawingContext context) {
		base.Render(context);

		var markers = Markers;
		var viewport = Bounds.Height; // shares the ListBox's own bounds
		if (markers is null || markers.Count == 0 || viewport <= 0 || TotalCount <= 0) return;

		// Mirror the scrollbar's own geometry: the thumb is viewport/extent of the
		// track, and its top travels over (viewport - thumbHeight) as the offset
		// goes 0..scrollableRange. A row's tick goes where the thumb top would be
		// with that row scrolled to the top. When everything fits (no scrolling)
		// fall back to a plain proportional position. Ticks are clamped so the
		// last one stays fully inside the control.
		var extent = TotalCount * RowHeight;
		var scrollableRange = extent - viewport;
		var thumbHeight = scrollableRange > 0 ? Math.Min(viewport, viewport * viewport / extent) : viewport;

		// A script that errors every frame adds tens of thousands of markers. Look each color up once,
		// and skip a tick that lands within a pixel of the one before it in the same color.
		string? colorKey = null;
		IBrush? brush = null;
		var lastY = double.NaN;

		foreach (var marker in markers) {
			if (marker.ColorKey != colorKey) {
				colorKey = marker.ColorKey;
				brush = this.TryFindResource(colorKey, out var resource) ? resource as IBrush : null;
				lastY = double.NaN;
			}
			if (brush is null) continue;

			double y;
			if (scrollableRange > 0) {
				var offsetToShowAtTop = marker.DisplayIndex * RowHeight;
				var thumbFraction = Math.Clamp(offsetToShowAtTop / scrollableRange, 0.0, 1.0);
				y = thumbFraction * (viewport - thumbHeight);
			} else {
				y = TotalCount <= 1 ? 0 : (double)marker.DisplayIndex / TotalCount * viewport;
			}

			y = Math.Min(y, viewport - MarkerHeight);

			if (Math.Abs(y - lastY) < 1) continue;
			lastY = y;

			var rect = new Rect(0, y, MarkerWidth, MarkerHeight);
			context.DrawRectangle(brush, null, rect, MarkerCornerRadius, MarkerCornerRadius);
		}
	}
}
