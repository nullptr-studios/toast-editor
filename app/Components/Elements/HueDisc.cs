/**
 * @file HueDisc.cs
 * @author Xein
 * @date 24 Dec 2026
 * @brief HSV wheel
 * @ingroup editor_components
 */

using System;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace editor.Components.Elements;

public sealed class HueDisc : ColorSurface {
	private const double RingWidth = 18;
	private const double RingGap = 7;

	private WriteableBitmap? m_ring;
	private WriteableBitmap? m_disc;
	private (double V, double Drop, double Coverage)[] m_discPixels = [];
	private double m_discHue = double.NaN;
	private (double Radius, double Scale) m_built;
	private bool m_onRing;

	private Point Center => new(Bounds.Width / 2, Bounds.Height / 2);
	private double OuterRadius => Math.Min(Bounds.Width, Bounds.Height) / 2;
	private double DiscRadius => OuterRadius - RingWidth - RingGap;

	/**
	 * @brief Draws the ring, the disc for the current hue and both handles
	 * @param context  Drawing context
	 */
	public override void Render(DrawingContext context) {
		if (Model is not { } model || DiscRadius <= ThumbRadius) return;
		var outer = OuterRadius;
		var disc = DiscRadius;
		var scale = RenderScale;

		if (m_built != (outer, scale)) {
			m_built = (outer, scale);
			m_discHue = double.NaN;
			BuildRing(outer, scale);
			BuildDisc(disc, scale);
		}

		if (m_discHue != model.H) {
			m_discHue = model.H;
			PaintDisc(PixelSide(disc, scale));
		}

		var center = Center;
		context.DrawImage(m_ring!, new Rect(center.X - outer, center.Y - outer, outer * 2, outer * 2));
		context.DrawImage(m_disc!, new Rect(center.X - disc, center.Y - disc, disc * 2, disc * 2));

		var angle = model.H * Math.PI / 180;
		var (hr, hg, hb) = ColorMath.HsvToRgb(model.H, 1, 1);
		DrawThumb(context, center + new Vector(Math.Cos(angle), -Math.Sin(angle)) * (outer - RingWidth / 2), ToColor(hr, hg, hb));

		var (u, v) = ColorMath.SquareToDisc(model.S * 2 - 1, model.V * 2 - 1);
		DrawThumb(context, center + new Vector(u, -v) * disc, ToColor(model.R, model.G, model.B));
	}

	/**
	 * @param model    Color to edit
	 * @param point    Pointer in local coordinates
	 * @param pressed  True on the press, which decides between the ring and the disc
	 */
	protected override void Pick(PickedColor model, Point point, bool pressed) {
		if (DiscRadius <= ThumbRadius) return;
		var offset = (Vector)(point - Center);
		if (pressed) m_onRing = offset.Length > DiscRadius + RingGap / 2;

		if (m_onRing) {
			model.SetHsv(Angle(offset.X, offset.Y), model.S, model.V);
			return;
		}

		var (x, y) = ColorMath.DiscToSquare(offset.X / DiscRadius, -offset.Y / DiscRadius);
		model.SetHsv(model.H, (x + 1) / 2, (y + 1) / 2);
	}

	/**
	 * @param model  Color to edit
	 * @param x      Saturation step
	 * @param y      Value step
	 */
	protected override void Nudge(PickedColor model, double x, double y) => model.SetHsv(model.H, model.S + x, model.V + y);

	/**
	 * @param x  Offset from the center, right
	 * @param y  Offset from the center, down
	 * @return Hue in degrees
	 */
	private static double Angle(double x, double y) => ColorMath.WrapHue(Math.Atan2(-y, x) * 180 / Math.PI);

	/**
	 * @brief Coverage of a pixel by a circle, for smooth edges
	 * @param inside  Distance from the pixel center to the edge, positive inside
	 * @param scale   Physical pixels per device-independent pixel
	 * @return 0..1
	 */
	private static double Coverage(double inside, double scale) => Math.Clamp(inside * scale + 0.5, 0, 1);

	private static int PixelSide(double radius, double scale) => (int)Math.Ceiling(radius * 2 * scale);

	private void BuildRing(double outer, double scale) {
		var side = PixelSide(outer, scale);
		Raster(ref m_ring, new PixelSize(side, side), (row, pixels) => {
			var y = (row + 0.5) * 2 * outer / side - outer;
			for (var i = 0; i < pixels.Length; i++) {
				var x = (i + 0.5) * 2 * outer / side - outer;
				var distance = Math.Sqrt(x * x + y * y);
				var coverage = Coverage(outer - distance, scale) * Coverage(distance - (outer - RingWidth), scale);
				var (r, g, b) = coverage > 0 ? ColorMath.HsvToRgb(Angle(x, y), 1, 1) : default;
				pixels[i] = Pack(r * 255, g * 255, b * 255, coverage);
			}
		});
	}

	/**
	 * @brief Precomputes saturation, value and coverage of every disc pixel, so a new hue is only a blend
	 * @param radius  Disc radius
	 * @param scale   Physical pixels per device-independent pixel
	 */
	private void BuildDisc(double radius, double scale) {
		var side = PixelSide(radius, scale);
		m_discPixels = new (double, double, double)[side * side];
		for (var row = 0; row < side; row++) {
			var y = (row + 0.5) * 2 / side - 1;
			for (var column = 0; column < side; column++) {
				var x = (column + 0.5) * 2 / side - 1;
				var coverage = Coverage((1 - Math.Sqrt(x * x + y * y)) * radius, scale);
				if (coverage <= 0) continue;
				var (s, v) = ColorMath.DiscToSquare(x, -y);
				(s, v) = ((s + 1) / 2, (v + 1) / 2);
				m_discPixels[row * side + column] = (v * 255, v * s * 255, coverage);
			}
		}
	}

	private void PaintDisc(int side) {
		var (r, g, b) = ColorMath.HsvToRgb(m_discHue, 1, 1);
		Raster(ref m_disc, new PixelSize(side, side), [MethodImpl(MethodImplOptions.AggressiveOptimization)] (row, pixels) => {
			for (var i = 0; i < pixels.Length; i++) {
				var (v, drop, coverage) = m_discPixels[row * side + i];
				pixels[i] = coverage <= 0 ? 0 : Pack(v - drop * (1 - r), v - drop * (1 - g), v - drop * (1 - b), coverage);
			}
		});
	}
}
