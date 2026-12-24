/**
 * @file LabPlane.cs
 * @author Xein
 * @date 24 Dec 2026
 * @brief L*a*b* field
 * @ingroup editor_components
 */

using System;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace editor.Components.Elements;

/**
 * @brief The sRGB gamut slice at the current L, which changes shape with L and always fills the control
 *
 * a runs left to right (green to red) and b bottom to top (blue to yellow), at the same scale. The
 * scale depends only on L, so it holds still while dragging on the shape. Picking outside the shape
 * moves the color to its edge.
 *
 * On scaled displays the shape is drawn at 1x while L is moving and at full resolution once it rests.
 *
 * @ingroup editor_components
 */
public sealed class LabPlane : ColorSurface {
	private const double EndMargin = 0.5;

	private const double Inset = ThumbRadius + 2;

	private const int EncodeSteps = 8192;

	private const double WellInside = 0.05;

	private static readonly double[] s_encode = BuildEncode();

	private readonly DispatcherTimer m_settle = new() { Interval = TimeSpan.FromMilliseconds(120) };

	private WriteableBitmap? m_slice;
	private Size m_sliceSize;
	private double m_sliceL = double.NaN;
	private double m_scale;

	private double m_centerA;
	private double m_centerB;

	private double m_unit = 1;

	public LabPlane() {
		m_settle.Tick += (_, _) => {
			m_settle.Stop();
			InvalidateVisual();
		};
	}

	/**
	 * @brief Draws the gamut slice and the handle
	 * @param context  Drawing context
	 */
	public override void Render(DrawingContext context) {
		var size = Bounds.Size;
		if (Model is not { } model || size.Width < 1 || size.Height < 1) return;

		var scale = RenderScale;
		if (m_slice is not null && m_sliceSize == size && m_sliceL != model.L && scale > 1) {
			m_settle.Stop();
			m_settle.Start();
		}

		if (m_settle.IsEnabled) scale = Math.Min(scale, 1);
		if (m_slice is null || m_sliceSize != size || m_scale != scale || m_sliceL != model.L) {
			(m_sliceSize, m_scale, m_sliceL) = (size, scale, model.L);
			var l = Fit(m_sliceL);
			PaintSlice(PixelSize.FromSize(size, scale), l);
		}

		context.DrawImage(m_slice!, new Rect(size));
		DrawThumb(context, ToPoint(model.LabA, model.LabB), ToColor(model.R, model.G, model.B));
	}

	/**
	 * @brief Stops the timer, the next time it's shown the shape is drawn sharp
	 * @param e  Attachment args
	 */
	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
		m_settle.Stop();
		base.OnDetachedFromVisualTree(e);
	}

	/**
	 * @param model    Color to edit
	 * @param point    Pointer in local coordinates
	 * @param pressed  Unused
	 */
	protected override void Pick(PickedColor model, Point point, bool pressed) {
		if (Bounds.Width < 1 || Bounds.Height < 1) return;
		Fit(model.L);
		var (a, b) = ToLab(point.X, point.Y);
		model.SetLab(model.L, a, b);
	}

	/**
	 * @param model  Color to edit
	 * @param x      a step
	 * @param y      b step
	 */
	protected override void Nudge(PickedColor model, double x, double y) =>
		model.SetLab(model.L, model.LabA + x * 100, model.LabB + y * 100);

	/**
	 * @brief Centers and scales the slice so it fills the control
	 * @param l  Lightness of the slice
	 * @return The lightness to draw, moved off pure black and white
	 */
	private double Fit(double l) {
		l = Math.Clamp(l, EndMargin, 100 - EndMargin);
		var (minA, maxA, minB, maxB) = ColorMath.SliceBounds(l);
		(m_centerA, m_centerB) = ((minA + maxA) / 2, (minB + maxB) / 2);
		m_unit = Math.Max((maxA - minA) / Math.Max(1, Bounds.Width - 2 * Inset), (maxB - minB) / Math.Max(1, Bounds.Height - 2 * Inset));
		return l;
	}

	private Point ToPoint(double a, double b) =>
		new(Bounds.Width / 2 + (a - m_centerA) / m_unit, Bounds.Height / 2 - (b - m_centerB) / m_unit);

	private (double A, double B) ToLab(double x, double y) =>
		(m_centerA + (x - Bounds.Width / 2) * m_unit, m_centerB - (y - Bounds.Height / 2) * m_unit);

	private static double[] BuildEncode() {
		var table = new double[EncodeSteps + 1];
		for (var i = 0; i <= EncodeSteps; i++) table[i] = ColorMath.ToEncoded((double)i / EncodeSteps) * 255;
		return table;
	}

	/**
	 * @brief Draws the gamut slice
	 *
	 * For a fixed L, a only moves X and b only moves Z, and RGB is linear in both. So the color of a
	 * pixel is a column's part plus a row's part, computed once each.
	 * @param size  Bitmap size in physical pixels
	 * @param l     Lightness of the slice
	 */
	private void PaintSlice(PixelSize size, double l) {
		var (neutral, _, _) = ColorMath.LabToLinear(l, 0, 0);
		var columns = new (double R, double G, double B)[size.Width + 1];
		for (var i = 0; i < columns.Length; i++) {
			var (a, _) = ToLab((i + 0.5) * Bounds.Width / size.Width, 0);
			var (r, g, b) = ColorMath.LabToLinear(l, a, 0);
			columns[i] = (r - neutral, g - neutral, b - neutral);
		}

		var rows = new (double R, double G, double B)[size.Height + 1];
		for (var i = 0; i < rows.Length; i++) {
			var (_, b) = ToLab(0, (i + 0.5) * Bounds.Height / size.Height);
			rows[i] = ColorMath.LabToLinear(l, 0, b);
		}

		// optimized from the first call
		Raster(ref m_slice, size, [MethodImpl(MethodImplOptions.AggressiveOptimization)] (y, pixels) => {
			var (rowR, rowG, rowB) = rows[y];
			var (downR, downG, downB) = (rows[y + 1].R - rowR, rows[y + 1].G - rowG, rows[y + 1].B - rowB);
			for (var x = 0; x < pixels.Length; x++) {
				var (r, g, b) = (columns[x].R + rowR, columns[x].G + rowG, columns[x].B + rowB);
				if (Math.Min(r, Math.Min(g, b)) > WellInside && Math.Max(r, Math.Max(g, b)) < 1 - WellInside) {
					pixels[x] = Pack(Encode(r), Encode(g), Encode(b), 1);
					continue;
				}

				var next = columns[x + 1];
				var coverage = Math.Min(Edge(r, next.R - columns[x].R, downR),
					Math.Min(Edge(g, next.G - columns[x].G, downG), Edge(b, next.B - columns[x].B, downB)));
				pixels[x] = coverage <= 0 ? 0 : Pack(Encode(r), Encode(g), Encode(b), Math.Min(1, coverage));
			}
		});

		static double Encode(double linear) => s_encode[(int)(Math.Clamp(linear, 0, 1) * EncodeSteps + 0.5)];

		// distance to the nearest limit in pixels
		static double Edge(double value, double right, double down) =>
			Math.Min(value, 1 - value) / Math.Max(Math.Sqrt(right * right + down * down), 1e-9) + 0.5;
	}
}
