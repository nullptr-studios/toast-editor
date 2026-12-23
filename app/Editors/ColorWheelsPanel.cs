/**
 * @file ColorWheelsPanel.cs
 * @author dario
 * @brief Lift/gamma/gain color wheels for an object field marked `"x-toast-widget": "color_wheels"`
 * @ingroup editor_editors
 * @date 27 Nov 2026
 */

// ColorWheelsPanel.cs
// 27 Nov 2026
//

using System.Linq;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using editor.Components.Elements;
using Lucide.Avalonia;

namespace editor.Editors;

/**
 * @brief Replaces an object field's child rows with three color wheels and brightness sliders
 *
 * GenericView puts one of these inside every object row; it only builds when its DataContext is a
 * GenericFieldVM with IsColorWheels. For each of Lift, Gamma and Gain it looks for a color3 child
 * named `lift` (`gamma`, `gain`) and a float child `lift_offset` (and so on), marks both
 * OwnedByWidget so their normal rows hide, and shows a ColorWheel bound to the color's X/Y/Z plus
 * a DragFloatBox for the offset, with a reset button. A pair that's missing or has the wrong type
 * is skipped and its fields keep their ordinary rows. The post-process schema in the voxels extension
 * is the one user.
 *
 * Schema side:
 * @code{.json}
 * "color_grading": { "x-toast-type": "color_grading", "x-toast-widget": "color_wheels" }
 * // where definitions.color_grading has lift/gamma/gain (color3) and lift_offset/... (float)
 * @endcode
 * It's built in code rather than XAML, which makes it a decent template for any other custom
 * object widget: hook DataContextChanged, check the field, claim children with OwnedByWidget.
 * @mainthread
 * @ingroup editor_editors
 */
public class ColorWheelsPanel : UserControl {
	// Wheels: (header label, color3 child name, float child name) for each wheel, top to bottom.
	// Hidden from doxygen, which misreads a tuple-array field as a function.
	private static readonly (string Label, string Tint, string Offset)[] Wheels = [
		("Lift", "lift", "lift_offset"),
		("Gamma", "gamma", "gamma_offset"),
		("Gain", "gain", "gain_offset")
	];

	public ColorWheelsPanel() {
		DataContextChanged += (_, _) => Build();
	}

	private void Build() {
		Content = null;
		// every object row hosts this panel so only the marked one claims children
		if (DataContext is not GenericFieldVM { IsColorWheels: true } group) return;

		var stack = new StackPanel { Spacing = 12, Margin = new(0, 4, 0, 4) };
		foreach (var (label, tintName, offsetName) in Wheels) {
			var tint = group.Children.FirstOrDefault(c => c.Name == tintName && c.IsColor3);
			var offset = group.Children.FirstOrDefault(c => c.Name == offsetName && c.IsFloat);
			if (tint is null || offset is null) continue;
			tint.OwnedByWidget = true;
			offset.OwnedByWidget = true;

			stack.Children.Add(BuildWheel(label, tint, offset));
		}

		Content = stack;
	}

	/**
	 * @param label   Header text
	 * @param tint    color3 field bound to the wheel
	 * @param offset  float field for brightness
	 * @return Header with reset button, the wheel, and the brightness box
	 */
	private static StackPanel BuildWheel(string label, GenericFieldVM tint, GenericFieldVM offset) {
		var wheel = new ColorWheel { HorizontalAlignment = HorizontalAlignment.Center };
		wheel.Bind(ColorWheel.RProperty, new Binding(nameof(GenericFieldVM.X)) { Source = tint, Mode = BindingMode.TwoWay });
		wheel.Bind(ColorWheel.GProperty, new Binding(nameof(GenericFieldVM.Y)) { Source = tint, Mode = BindingMode.TwoWay });
		wheel.Bind(ColorWheel.BProperty, new Binding(nameof(GenericFieldVM.Z)) { Source = tint, Mode = BindingMode.TwoWay });

		var brightness = new DragFloatBox {
			Minimum = offset.Minimum, Maximum = offset.Maximum, CoarseStep = 0.01f, Classes = { "compact-field" }
		};
		brightness.Bind(DragFloatBox.ValueProperty,
			new Binding(nameof(GenericFieldVM.FloatVal)) { Source = offset, Mode = BindingMode.TwoWay });
		ToolTip.SetTip(brightness, "Brightness");

		var reset = new Button {
			Classes = { "icon-btn", "compact-control" },
			Content = new LucideIcon { Kind = LucideIconKind.RotateCcw, Size = 14, StrokeWidth = 2.5 },
			VerticalAlignment = VerticalAlignment.Center
		};
		ToolTip.SetTip(reset, $"Reset {label.ToLowerInvariant()}");
		reset.Click += (_, _) => {
			wheel.Reset();
			offset.FloatVal = 0f;
		};

		var header = new DockPanel();
		DockPanel.SetDock(reset, Avalonia.Controls.Dock.Right);
		header.Children.Add(reset);
		header.Children.Add(new TextBlock {
			Text = label, Classes = { "lbl", "compact-text" }, VerticalAlignment = VerticalAlignment.Center
		});

		return new StackPanel { Spacing = 4, Margin = new(4, 0), Children = { header, wheel, brightness } };
	}
}
