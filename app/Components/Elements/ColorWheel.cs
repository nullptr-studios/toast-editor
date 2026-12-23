/**
 * @file ColorWheel.cs
 * @author dario
 * @date 27 Nov 2026
 * @brief Color-grading tint wheel: drag a dot around a hue ring to set an RGB multiplier near (1, 1, 1)
 * @ingroup editor_components
 */

// ColorWheel.cs
// 27 Nov 2026
//

using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;

namespace editor.Components.Elements;

/**
 * @brief Lift/gamma/gain-style tint wheel, drawn by hand in Render()
 *
 * The value is an RGB multiplier (R, G, B) that sits around white. Internally the wheel works in
 * BT.709 chroma: the dot's position is (Cb, Cr), the rim is a chroma of 0.3, and TintFromChroma()
 * turns it back into RGB with luma kept at 1. So dragging never changes brightness, only tint.
 *
 * Drags are relative (moving the mouse nudges the dot; it doesn't jump to where you click) at 0.2 of
 * the pointer motion, or 0.02 with Shift held. Double click resets to (1, 1, 1). Size is 120 px when
 * unconstrained, otherwise the available width up to 160.
 *
 * ColorWheelsPanel builds three of these for the post-process grading fields. It's a plain Control,
 * not templated, so there's no theme or style class.
 *
 * @code
 * var wheel = new ColorWheel { HorizontalAlignment = HorizontalAlignment.Center };
 * wheel.Bind(ColorWheel.RProperty, new Binding(nameof(GenericFieldVM.X)) { Source = tint, Mode = BindingMode.TwoWay });
 * @endcode
 * @ingroup editor_components
 */
public class ColorWheel : Control {
	private const double RimChroma = 0.3;

	private const int RingSegments = 180;
	private const double FineFactor = 0.1;

	private const double DragFactor = 0.2;

	public static readonly StyledProperty<float> RProperty =
		AvaloniaProperty.Register<ColorWheel, float>(nameof(R), 1f, defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<float> GProperty =
		AvaloniaProperty.Register<ColorWheel, float>(nameof(G), 1f, defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<float> BProperty =
		AvaloniaProperty.Register<ColorWheel, float>(nameof(B), 1f, defaultBindingMode: BindingMode.TwoWay);

	private Point m_lastPointer;
	private bool m_dragging;

	static ColorWheel() {
		AffectsRender<ColorWheel>(RProperty, GProperty, BProperty);
		Debug.Assert(RoundTrips(0.1, -0.2) && RoundTrips(-0.3, 0.0) && RoundTrips(0.0, 0.25));
	}

	public ColorWheel() {
		Cursor = new Cursor(StandardCursorType.Hand);
		ToolTip.SetTip(this, "Drag to tint, Shift for fine, double click to reset");
	}

	public float R { get => GetValue(RProperty); set => SetValue(RProperty, value); }
	public float G { get => GetValue(GProperty); set => SetValue(GProperty, value); }
	public float B { get => GetValue(BProperty); set => SetValue(BProperty, value); }

	/**
	 * @fn TintFromChroma(double cb, double cr)
	 * @brief Converts BT.709 chroma at luma 1 to an RGB tint
	 * @param cb Blue-difference chroma
	 * @param cr Red-difference chroma
	 * @return RGB multiplier; (0, 0) gives (1, 1, 1)
	 */
	public static (float R, float G/**< Not a real member: part of the tuple doxygen splits out. */, float B) TintFromChroma(double cb, double cr) {
		return ((float)(1.0 + 1.5748 * cr), (float)(1.0 - 0.1873 * cb - 0.4681 * cr), (float)(1.0 + 1.8556 * cb));
	}

	/**
	 * @brief @fn ChromaFromTint(float r, float g, float b)
	 * @brief Inverse of TintFromChroma(): the BT.709 chroma of an RGB tint, luma is dropped
	 * @param r  Red
	 * @param g  Green
	 * @param b  Blue
	 * @return (Cb, Cr)
	 */
	public static (double Cb, double Cr) ChromaFromTint(float r, float g, float b) {
		var luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
		return ((b - luma) / 1.8556, (r - luma) / 1.5748);
	}

	/**
	 * @brief Self-test for the static constructor's Debug.Assert
	 * @param cb  Chroma
	 * @param cr  Chroma
	 * @return True if chroma -> tint -> chroma stays within 1e-3
	 */
	private static bool RoundTrips(double cb, double cr) {
		var (r, g, b) = TintFromChroma(cb, cr);
		var (cb2, cr2) = ChromaFromTint(r, g, b);
		return Math.Abs(cb - cb2) < 1e-3 && Math.Abs(cr - cr2) < 1e-3;
	}

	/**
	 * @brief Square: 120 px with no width limit, otherwise the available width capped at 160
	 * @param availableSize  Space offered
	 * @return Desired size
	 */
	protected override Size MeasureOverride(Size availableSize) {
		var side = double.IsInfinity(availableSize.Width) ? 120 : Math.Min(availableSize.Width, 160);
		return new Size(side, side);
	}

	/**
	 * @brief Draws the disc, the hue ring, the crosshair and the current tint dot
	 * @param context  Drawing context
	 */
	public override void Render(DrawingContext context) {
		var radius = Math.Min(Bounds.Width, Bounds.Height) / 2 - 2;
		if (radius <= 4) return;
		var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
		var ringInner = radius * 0.9;

		// Bg1 disc, then the outer 10% as a hue ring. The ring is RingSegments thick radial lines,
		// each 1.6x as wide as its arc share so neighbors overlap and there are no gaps. Ring colors
		// are drawn at twice the rim chroma so they read clearly; screen Y is flipped against Cr.
		context.DrawEllipse(new SolidColorBrush(EditorColorPalette.Resolve("Bg1")), null, center, radius, radius);

		var thickness = 2 * Math.PI * radius / RingSegments * 1.6;
		for (var i = 0; i < RingSegments; i++) {
			var angle = 2 * Math.PI * i / RingSegments;
			var (dx, dy) = (Math.Cos(angle), -Math.Sin(angle));
			var pen = new Pen(new SolidColorBrush(DisplayColor(dx, -dy, 2.0)), thickness);
			context.DrawLine(pen, center + new Vector(dx, dy) * ringInner, center + new Vector(dx, dy) * radius);
		}

		var cross = new Pen(new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)));
		context.DrawLine(cross, center - new Vector(ringInner, 0), center + new Vector(ringInner, 0));
		context.DrawLine(cross, center - new Vector(0, ringInner), center + new Vector(0, ringInner));

		// The dot sits at the current chroma scaled so RimChroma lands on the ring's inner edge,
		// with a faint line back to the center so small offsets are still visible.
		var (cb, cr) = ChromaFromTint(R, G, B);
		var dot = center + new Vector(cb, -cr) * (ringInner / RimChroma);
		context.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255))), center, dot);
		context.DrawEllipse(
			new SolidColorBrush(DisplayColor(cb / RimChroma, cr / RimChroma, 1.0)), new Pen(Brushes.White, 1.5), dot, 5, 5);
	}

	/**
	 * @brief Screen color for a point on the wheel
	 *
	 * Tints are all close to white, so they're remapped from 0.35..1.65 to 0..255 to make the hue visible.
	 * @param cb        Chroma as a fraction of RimChroma
	 * @param cr        Same for Cr
	 * @param strength  Extra chroma multiplier
	 * @return 8-bit display color
	 */
	private static Color DisplayColor(double cb, double cr, double strength) {
		var (r, g, b) = TintFromChroma(cb * RimChroma * strength, cr * RimChroma * strength);
		static byte Channel(float v) {
			return (byte)Math.Clamp((v - 0.35) * 255 / 1.3, 0, 255);
		}

		return Color.FromRgb(Channel(r), Channel(g), Channel(b));
	}

	/**
	 * @brief Double click resets; a single left press starts a relative drag
	 * @param e  Press event
	 */
	protected override void OnPointerPressed(PointerPressedEventArgs e) {
		base.OnPointerPressed(e);
		if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		if (e.ClickCount == 2) {
			Reset();
			e.Handled = true;
			return;
		}

		m_dragging = true;
		m_lastPointer = e.GetPosition(this);
		e.Pointer.Capture(this);
		e.Handled = true;
	}

	/**
	 * @brief Moves the tint by the pointer delta, clamped to the rim
	 * @param e  Move event
	 */
	protected override void OnPointerMoved(PointerEventArgs e) {
		base.OnPointerMoved(e);
		if (!m_dragging) return;
		// Convert pixel delta to chroma: the inner ring radius maps to RimChroma, then scale down by
		// DragFactor (and FineFactor with Shift). Up on screen is +Cr. Clamp the result to the rim
		// circle, keeping its direction, so you can sweep around the edge.
		var position = e.GetPosition(this);
		var delta = position - m_lastPointer;
		m_lastPointer = position;

		var radius = Math.Min(Bounds.Width, Bounds.Height) / 2 * 0.9;
		if (radius <= 0) return;
		var scale = RimChroma / radius * DragFactor * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? FineFactor : 1.0);
		var (cb, cr) = ChromaFromTint(R, G, B);
		cb += delta.X * scale;
		cr -= delta.Y * scale;

		var length = Math.Sqrt(cb * cb + cr * cr);
		if (length > RimChroma) {
			cb *= RimChroma / length;
			cr *= RimChroma / length;
		}

		(R, G, B) = TintFromChroma(cb, cr);
		e.Handled = true;
	}

	/**
	 * @brief Ends the drag and releases capture
	 * @param e  Release event
	 */
	protected override void OnPointerReleased(PointerReleasedEventArgs e) {
		base.OnPointerReleased(e);
		if (!m_dragging) return;
		m_dragging = false;
		e.Pointer.Capture(null);
	}

	/**
	 * @brief Ends the drag if something else steals the pointer
	 * @param e  Capture-lost event
	 */
	protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
		base.OnPointerCaptureLost(e);
		m_dragging = false;
	}

	public void Reset() {
		(R, G, B) = (1f, 1f, 1f);
	}
}
