/**
 * @file CheckerBrush.cs
 * @author Xein
 * @date 05 Jun 2026
 * @brief Checkerboard brush drawn behind transparent thumbnails and previews
 * @ingroup editor_assets
 */

using Avalonia;
using Avalonia.Media;

namespace editor.Assets;

/**
 * @brief Shared dark checkerboard (10 px squares, #1e1e1e and #303030)
 * @ingroup editor_assets
 * @mainthread
 */
public static class CheckerBrush {
	private static IBrush? s_instance;
	public static IBrush Instance => s_instance ??= Create();

	/**
	 * @brief Builds a 20 px tile: dark background with two light squares
	 * @return Tiled drawing brush
	 */
	private static IBrush Create() {
		const int s = 10;
		var dark = new SolidColorBrush(Color.FromRgb(0x1e, 0x1e, 0x1e));
		var light = new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x30));

		var group = new DrawingGroup();
		group.Children.Add(new GeometryDrawing {
			Brush = dark,
			Geometry = new RectangleGeometry { Rect = new Rect(0, 0, s * 2, s * 2) }
		});
		group.Children.Add(new GeometryDrawing {
			Brush = light,
			Geometry = Geometry.Parse($"M0,0 H{s} V{s} H0Z M{s},{s} H{s * 2} V{s * 2} H{s}Z")
		});

		return new DrawingBrush {
			Drawing = group,
			TileMode = TileMode.Tile,
			DestinationRect = new RelativeRect(0, 0, s * 2, s * 2, RelativeUnit.Absolute),
			Stretch = Stretch.None
		};
	}
}
