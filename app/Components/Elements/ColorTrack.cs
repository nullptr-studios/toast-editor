/**
 * @file ColorTrack.cs
 * @author Xein
 * @date 24 Dec 2026
 * @brief Slider with a gradient color
 * @ingroup editor_components
 */

using System.Linq;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using editor.Assets;

namespace editor.Components.Elements;

/// What a ColorTrack edits
public enum ColorChannel {
	Red,
	Green,
	Blue,
	Alpha,
	Lightness
}

public sealed class ColorTrack : ColorSurface {
	private const int LightnessStops = 20;
	private const double Radius = 6;
	private const double HandleSize = 6;

	public static readonly StyledProperty<ColorChannel> ChannelProperty =
		AvaloniaProperty.Register<ColorTrack, ColorChannel>(nameof(Channel));

	public static readonly StyledProperty<Orientation> OrientationProperty =
		AvaloniaProperty.Register<ColorTrack, Orientation>(nameof(Orientation));

	static ColorTrack() {
		AffectsRender<ColorTrack>(ChannelProperty, OrientationProperty);
	}

	public ColorChannel Channel { get => GetValue(ChannelProperty); set => SetValue(ChannelProperty, value); }
	public Orientation Orientation { get => GetValue(OrientationProperty); set => SetValue(OrientationProperty, value); }

	private bool IsVertical => Orientation == Orientation.Vertical;

	/**
	 * @brief Draws the gradient and the handle
	 * @param context  Drawing context
	 */
	public override void Render(DrawingContext context) {
		if (Model is not { } model) return;
		var track = new Rect(Bounds.Size);
		if (Channel == ColorChannel.Alpha) context.DrawRectangle(CheckerBrush.Instance, null, track, Radius, Radius);
		context.DrawRectangle(Gradient(model), null, track, Radius, Radius);

		// the handle stays inside the rounded ends
		var value = Read(model);
		var length = (IsVertical ? track.Height : track.Width) - HandleSize;
		var handle = IsVertical
			? new Rect(0, (1 - value) * length, track.Width, HandleSize)
			: new Rect(value * length, 0, HandleSize, track.Height);
		context.DrawRectangle(Brush(IsKeyboardFocused ? "Red" : "Text"), new Pen(Brush("Bg1")), handle.Deflate(0.5), 2, 2);

		static IBrush Brush(string key) => new SolidColorBrush(EditorColorPalette.Resolve(key));
	}

	/**
	 * @param model    Color to edit
	 * @param point    Pointer in local coordinates
	 * @param pressed  Unused
	 */
	protected override void Pick(PickedColor model, Point point, bool pressed) {
		var length = (IsVertical ? Bounds.Height : Bounds.Width) - HandleSize;
		if (length <= 0) return;
		var position = ((IsVertical ? point.Y : point.X) - HandleSize / 2) / length;
		Write(model, IsVertical ? 1 - position : position);
	}

	/**
	 * @param model  Color to edit
	 * @param x      Step along a horizontal track
	 * @param y      Step along a vertical track, also works on a horizontal one
	 */
	protected override void Nudge(PickedColor model, double x, double y) => Write(model, Read(model) + x + y);

	/**
	 * @param model  Color to read
	 * @return The channel in 0..1
	 */
	private double Read(PickedColor model) => Channel switch {
		ColorChannel.Red => model.R,
		ColorChannel.Green => model.G,
		ColorChannel.Blue => model.B,
		ColorChannel.Alpha => model.Alpha,
		_ => model.L / 100
	};

	/**
	 * @param model  Color to edit
	 * @param value  Channel in 0..1, the model clamps it
	 */
	private void Write(PickedColor model, double value) {
		switch (Channel) {
			case ColorChannel.Red:
				model.SetRgb(value, model.G, model.B);
				break;
			case ColorChannel.Green:
				model.SetRgb(model.R, value, model.B);
				break;
			case ColorChannel.Blue:
				model.SetRgb(model.R, model.G, value);
				break;
			case ColorChannel.Alpha:
				model.SetAlpha(value);
				break;
			default:
				model.SetLightness(value * 100);
				break;
		}
	}

	/**
	 * @param model  Current color
	 * @return Brush from the low to the high end of the track
	 */
	private LinearGradientBrush Gradient(PickedColor model) {
		var full = ToColor(model.R, model.G, model.B);
		Color[] colors = Channel switch {
			ColorChannel.Red => [ToColor(0, model.G, model.B), ToColor(1, model.G, model.B)],
			ColorChannel.Green => [ToColor(model.R, 0, model.B), ToColor(model.R, 1, model.B)],
			ColorChannel.Blue => [ToColor(model.R, model.G, 0), ToColor(model.R, model.G, 1)],
			ColorChannel.Alpha => [new Color(0, full.R, full.G, full.B), full],
			_ => [.. Enumerable.Range(0, LightnessStops + 1).Select(i => {
				var (r, g, b) = model.AtLightness(100.0 * i / LightnessStops);
				return ToColor(r, g, b);
			})]
		};

		var brush = new LinearGradientBrush {
			StartPoint = IsVertical ? RelativePoint.BottomRight : RelativePoint.TopLeft,
			EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative)
		};
		for (var i = 0; i < colors.Length; i++) brush.GradientStops.Add(new GradientStop(colors[i], (double)i / (colors.Length - 1)));
		return brush;
	}
}
