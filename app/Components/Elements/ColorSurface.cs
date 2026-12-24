/**
 * @file ColorSurface.cs
 * @author Xein
 * @date 24 Dec 2026
 * @brief Base of the custom parts of the color picker
 * @ingroup editor_components
 */

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering;

namespace editor.Components.Elements;

public abstract class ColorSurface : Control, ICustomHitTest {
	protected const double ThumbRadius = 7;

	private static readonly IPen s_thumbShade = new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 4);

	private PickedColor? m_model;
	private bool m_dragging;

	protected ColorSurface() {
		Focusable = true;
		Cursor = new Cursor(StandardCursorType.Hand);
	}

	protected bool IsKeyboardFocused { get; private set; }

	public PickedColor? Model {
		get => m_model;
		set {
			if (m_model is not null) m_model.Changed -= InvalidateVisual;
			m_model = value;
			if (m_model is not null) m_model.Changed += InvalidateVisual;
			InvalidateVisual();
		}
	}

	/**
	 * @brief Takes presses anywhere in the bounds, also where nothing is drawn
	 * @param point  Point in local coordinates
	 * @return True inside the bounds
	 */
	public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

	/**
	 * @brief Sets the model from a pointer position
	 * @param model    Color to edit
	 * @param point    Pointer in local coordinates, can be outside the bounds during a drag
	 * @param pressed  True on the press that starts the drag
	 */
	protected abstract void Pick(PickedColor model, Point point, bool pressed);

	/**
	 * @brief Moves the color with the arrow keys
	 * @param model  Color to edit
	 * @param x      Right is positive, a hundredth of the range, or a thousandth with Shift
	 * @param y      Up is positive
	 */
	protected abstract void Nudge(PickedColor model, double x, double y);

	/**
	 * @brief Draws the round handle: the color inside a white ring, red while focused from the keyboard
	 * @param context  Drawing context
	 * @param center   Handle center
	 * @param fill     Color under the handle
	 */
	protected void DrawThumb(DrawingContext context, Point center, Color fill) {
		context.DrawEllipse(null, s_thumbShade, center, ThumbRadius, ThumbRadius);
		var ring = new SolidColorBrush(EditorColorPalette.Resolve(IsKeyboardFocused ? "Red" : "Text"));
		context.DrawEllipse(new SolidColorBrush(fill), new Pen(ring, 2), center, ThumbRadius, ThumbRadius);
	}

	/**
	 * @param r  Red in 0..1
	 * @param g  Green
	 * @param b  Blue
	 * @return Opaque Avalonia color
	 */
	protected static Color ToColor(double r, double g, double b) =>
		Color.FromRgb(ColorMath.ToByte(r), ColorMath.ToByte(g), ColorMath.ToByte(b));

	/**
	 * @brief Writes one row of a bitmap
	 * @param y    Row index
	 * @param row  Premultiplied pixels, see Pack()
	 */
	protected delegate void RowShader(int y, Span<uint> row);

	/**
	 * @brief Refills a bitmap row by row
	 *
	 * The bitmap is in physical pixels at 96 DPI, so drawing it into a rectangle scales it to fit.
	 * @param bitmap  Bitmap to refill, replaced when the size changed
	 * @param pixels  Size in physical pixels
	 * @param shade   Fills a row
	 */
	protected static unsafe void Raster(ref WriteableBitmap? bitmap, PixelSize pixels, RowShader shade) {
		if (bitmap is null || bitmap.PixelSize != pixels)
			bitmap = new WriteableBitmap(pixels, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

		using var frame = bitmap.Lock();
		for (var y = 0; y < pixels.Height; y++)
			shade(y, new Span<uint>((byte*)frame.Address + (long)y * frame.RowBytes, pixels.Width));
	}

	/**
	 * @param r         Red in 0..255
	 * @param g         Green
	 * @param b         Blue
	 * @param coverage  Alpha in 0..1
	 * @return Premultiplied BGRA pixel
	 */
	protected static uint Pack(double r, double g, double b, double coverage) =>
		((uint)(255 * coverage + 0.5) << 24) | ((uint)(r * coverage + 0.5) << 16) |
		((uint)(g * coverage + 0.5) << 8) | (uint)(b * coverage + 0.5);

	protected double RenderScale => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

	/**
	 * @brief Left press starts a drag and picks right away
	 * @param e  Press event
	 */
	protected override void OnPointerPressed(PointerPressedEventArgs e) {
		base.OnPointerPressed(e);
		if (m_model is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		m_dragging = true;
		e.Pointer.Capture(this);
		Focus(NavigationMethod.Pointer);
		Pick(m_model, e.GetPosition(this), true);
		e.Handled = true;
	}

	/**
	 * @brief Follows the pointer while dragging
	 * @param e  Move event
	 */
	protected override void OnPointerMoved(PointerEventArgs e) {
		base.OnPointerMoved(e);
		if (!m_dragging || m_model is null) return;
		Pick(m_model, e.GetPosition(this), false);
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
		e.Handled = true;
	}

	/**
	 * @brief Ends the drag if something else steals the pointer
	 * @param e  Capture-lost event
	 */
	protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) {
		base.OnPointerCaptureLost(e);
		m_dragging = false;
	}

	/**
	 * @brief Arrow keys nudge the color
	 * @param e  Key event
	 */
	protected override void OnKeyDown(KeyEventArgs e) {
		base.OnKeyDown(e);
		if (m_model is null) return;
		var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.001 : 0.01;
		var (x, y) = e.Key switch {
			Key.Left => (-step, 0.0),
			Key.Right => (step, 0.0),
			Key.Down => (0.0, -step),
			Key.Up => (0.0, step),
			_ => (0.0, 0.0)
		};
		if (x == 0 && y == 0) return;
		Nudge(m_model, x, y);
		e.Handled = true;
	}

	/**
	 * @brief Remembers if focus came from the keyboard, the thumb shows it
	 * @param e  Focus event
	 */
	protected override void OnGotFocus(FocusChangedEventArgs e) {
		base.OnGotFocus(e);
		IsKeyboardFocused = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;
		InvalidateVisual();
	}

	/**
	 * @param e  Focus event
	 */
	protected override void OnLostFocus(FocusChangedEventArgs e) {
		base.OnLostFocus(e);
		IsKeyboardFocused = false;
		InvalidateVisual();
	}
}
