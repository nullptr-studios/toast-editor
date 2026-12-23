/**
 * @file DragVectorBoxBase.cs
 * @author Xein
 * @date 23 Jun 2026
 * @brief Base for the vector fields: one colored axis label and DragFloatBox per component, compacting as the width shrinks
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using editor.Engine;

namespace editor.Components.Elements;

/**
 * @brief Row of labeled float fields for a vector, built in code rather than from a template
 *
 * Each component is a colored chip with its label (X red, Y green, Z blue, W magenta) glued to a
 * DragFloatBox. All the boxes share Unit, Minimum, Maximum, Decimals, CoarseStep, FineStep and
 * DragSensitivity from this control, and bind their value two-way to the subclass's X/Y/Z/W.
 *
 * The control picks a layout every measure, from roomiest to tightest, and rebuilds its child
 * only when the choice changes:
 *
 * 1. full: label chips, all decimals, unit
 * 2. no unit
 * 3. thin 4 px color bars instead of label chips
 * 4. one decimal fewer at a time, down to zero
 * 5. if even that doesn't fit, stack the components vertically at full detail
 *
 * Fit is estimated by measuring each component's text with FormattedText, so it follows the actual
 * values: a vector of big numbers compacts sooner.
 *
 * It's a Decorator, not a TemplatedControl, so there's no ControlTheme. The `compact-vector` class is
 * checked directly in code: font 13 instead of 15, spacing 4 instead of 8, label 20 instead of 24, and
 * the inner boxes get `compact-field`. Use `compact-vector`, not `compact-field`, on these.
 *
 * Copy/paste: with CopyCommand or PasteCommand set, the whole control gets "Copy Vector"/"Paste"
 * (parameter null) and each component gets "Copy X", "Copy Vector" and "Paste" with the component
 * index as parameter.
 *
 * @code{.xml}
 * <elements:DragVec3Box Classes="compact-vector"
 *                       X="{Binding X, Mode=TwoWay}"
 *                       Y="{Binding Y, Mode=TwoWay}"
 *                       Z="{Binding Z, Mode=TwoWay}" />
 * @endcode
 * @ingroup editor_components
 */
public abstract class DragVectorBoxBase : Decorator {
	private const double Radius = 6;
	private bool IsCompact => Classes.Contains("compact-vector");
	private double Spacing => IsCompact ? 4 : 8;
	private double LabelWidth => IsCompact ? 20 : 24;
	private const double ThinLabelWidth = 4;
	private double FontSize => IsCompact ? 13 : 15;
	private double BoxPadding => IsCompact ? 12 : 16;
	private const double SignWidth = 8;
	private const double BoxBreath = 4;

	private static readonly FontFamily Font = new("FiraCode Nerd Font,Consolas,monospace");

	public static readonly StyledProperty<string?> UnitProperty =
		AvaloniaProperty.Register<DragVectorBoxBase, string?>(nameof(Unit));

	public static readonly StyledProperty<double> MinimumProperty =
		AvaloniaProperty.Register<DragVectorBoxBase, double>(nameof(Minimum), double.NegativeInfinity);

	public static readonly StyledProperty<double> MaximumProperty =
		AvaloniaProperty.Register<DragVectorBoxBase, double>(nameof(Maximum), double.PositiveInfinity);

	public static readonly StyledProperty<int> DecimalsProperty =
		AvaloniaProperty.Register<DragVectorBoxBase, int>(nameof(Decimals), 3);

	public static readonly StyledProperty<float> CoarseStepProperty =
		AvaloniaProperty.Register<DragVectorBoxBase, float>(nameof(CoarseStep), 1f);

	public static readonly StyledProperty<float> FineStepProperty =
		AvaloniaProperty.Register<DragVectorBoxBase, float>(nameof(FineStep), 0.001f);

	public static readonly StyledProperty<double> DragSensitivityProperty =
		AvaloniaProperty.Register<DragVectorBoxBase, double>(nameof(DragSensitivity), 4.0);

	public static readonly StyledProperty<ICommand?> CopyCommandProperty =
		AvaloniaProperty.Register<DragVectorBoxBase, ICommand?>(nameof(CopyCommand));

	public static readonly StyledProperty<ICommand?> PasteCommandProperty =
		AvaloniaProperty.Register<DragVectorBoxBase, ICommand?>(nameof(PasteCommand));

	private Compaction m_level;

	protected DragVectorBoxBase() {
		HorizontalAlignment = HorizontalAlignment.Stretch;
	}

	public string? Unit {
		get => GetValue(UnitProperty);
		set => SetValue(UnitProperty, value);
	}

	public double Minimum {
		get => GetValue(MinimumProperty);
		set => SetValue(MinimumProperty, value);
	}

	public double Maximum {
		get => GetValue(MaximumProperty);
		set => SetValue(MaximumProperty, value);
	}

	public int Decimals {
		get => GetValue(DecimalsProperty);
		set => SetValue(DecimalsProperty, value);
	}

	public float CoarseStep {
		get => GetValue(CoarseStepProperty);
		set => SetValue(CoarseStepProperty, value);
	}

	public float FineStep {
		get => GetValue(FineStepProperty);
		set => SetValue(FineStepProperty, value);
	}

	public double DragSensitivity {
		get => GetValue(DragSensitivityProperty);
		set => SetValue(DragSensitivityProperty, value);
	}

	public ICommand? CopyCommand {
		get => GetValue(CopyCommandProperty);
		set => SetValue(CopyCommandProperty, value);
	}

	public ICommand? PasteCommand {
		get => GetValue(PasteCommandProperty);
		set => SetValue(PasteCommandProperty, value);
	}

	protected abstract int AxisCount { get; }

	protected abstract AxisSpec[] BuildAxes();

	/**
	 * @brief Chooses a compaction level for the width and rebuilds the child if it changed
	 * @param availableSize  Space offered
	 * @return Base measure result
	 */
	protected override Size MeasureOverride(Size availableSize) {
		var level = ChooseLevel(availableSize.Width);
		if (Child is null || level != m_level) {
			m_level = level;
			Child = BuildContent(level);
		}

		return base.MeasureOverride(availableSize);
	}

	private IEnumerable<Compaction> Ladder() {
		var max = Math.Max(0, Decimals);
		yield return new Compaction(true, false, max, false);  // full
		yield return new Compaction(false, false, max, false); // drop unit
		yield return new Compaction(false, true, max, false);  // thin label
		for (var d = max - 1; d >= 0; d--)                     // trim decimals one place at a time
			yield return new Compaction(false, true, d, false);
	}

	/**
	 * @param available  Width offered
	 * @return First ladder level that fits, full when unbounded, or the vertical layout when none fit
	 */
	private Compaction ChooseLevel(double available) {
		var full = new Compaction(true, false, Math.Max(0, Decimals), false);
		if (double.IsInfinity(available)) return full;

		foreach (var level in Ladder())
			if (FitsAt(level, available))
				return level;

		return full with { Vertical = true };
	}

	/**
	 * @brief Estimates whether a horizontal layout fits
	 *
	 * Sums, per component: label width, sign width for negatives, measured value text (with unit if shown), box padding
	 * and BoxBreath, plus spacing between components.
	 * @param level      Layout to test
	 * @param available  Width offered
	 * @return True if the estimate is within @p available
	 */
	private bool FitsAt(Compaction level, double available) {
		var axes = BuildAxes();
		var typeface = new Typeface(Font);
		var labelWidth = level.ThinLabel ? ThinLabelWidth : LabelWidth;
		var unit = level.ShowUnit && !string.IsNullOrEmpty(Unit) ? " " + Unit : "";

		var total = Spacing * (axes.Length - 1);
		foreach (var axis in axes) {
			var value = GetValue(axis.Value);
			var text = Math.Abs((double)value).ToString("F" + level.Decimals, CultureInfo.InvariantCulture) + unit;
			var line = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
				typeface, FontSize, null);
			var sign = value < 0f ? SignWidth : 0;
			total += labelWidth + sign + line.Width + BoxPadding + BoxBreath;
		}

		return total <= available;
	}

	/**
	 * @brief Builds a Grid with one star column per component, or one auto row each when vertical
	 * @param level  Chosen layout
	 * @return The new child
	 */
	private Control BuildContent(Compaction level) {
		var vertical = level.Vertical;
		var axes = BuildAxes();
		var grid = new Grid();

		// Horizontal uses equal star columns so every component gets the same width whatever its
		// value; vertical gives each its own auto-height row.
		if (vertical) {
			for (var i = 0; i < axes.Length; i++)
				grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
		} else {
			grid.ColumnSpacing = Spacing;
			for (var i = 0; i < axes.Length; i++)
				grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
		}

		for (var i = 0; i < axes.Length; i++) {
			var cell = BuildCell(axes[i], i, axes.Length, level);
			if (vertical) Grid.SetRow(cell, i);
			else Grid.SetColumn(cell, i);
			grid.Children.Add(cell);
		}

		return grid;
	}

	/**
	 * @brief Builds one component: the axis chip (or thin bar) plus a DragFloatBox bound back to this control
	 *
	 * In the vertical layout the corners are only rounded on the first and last rows, so the stack reads as one block,
	 * and it always shows the unit and all decimals.
	 * @param spec   Component description
	 * @param index  Component index
	 * @param count  Component count
	 * @param level  Chosen layout
	 * @return The cell Grid
	 */
	private Control BuildCell(AxisSpec spec, int index, int count, Compaction level) {
		var vertical = level.Vertical;
		var thinLabel = !vertical && level.ThinLabel;
		var showUnit = vertical || level.ShowUnit;
		var decimals = vertical ? Math.Max(0, Decimals) : level.Decimals;

		// CornerRadius args are (tl, tr, br, bl).
		CornerRadius labelCorner, boxCorner;
		if (!vertical) {
			labelCorner = new CornerRadius(Radius, 0, 0, Radius);
			boxCorner = new CornerRadius(0, Radius, Radius, 0);
		} else {
			var first = index == 0;
			var last = index == count - 1;
			labelCorner = new CornerRadius(first ? Radius : 0, 0, 0, last ? Radius : 0);
			boxCorner = new CornerRadius(0, first ? Radius : 0, last ? Radius : 0, 0);
		}

		Border chip;
		if (thinLabel) {
			// keep the axis color as a thin vertical bar
			chip = new Border {
				Background = Brush(spec.ColorKey),
				CornerRadius = labelCorner,
				Width = ThinLabelWidth,
				VerticalAlignment = VerticalAlignment.Stretch
			};
		} else {
			var chipText = new TextBlock {
				Foreground = Brush("Bg1"),
				FontFamily = Font,
				FontSize = FontSize,
				FontWeight = FontWeight.Bold,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center,
				[!TextBlock.TextProperty] = this[!spec.Label]
			};

			chip = new Border {
				Background = Brush(spec.ColorKey),
				CornerRadius = labelCorner,
				MinWidth = LabelWidth,
				VerticalAlignment = VerticalAlignment.Stretch,
				Child = chipText
			};
		}

		// The inner box takes everything from this control through bindings, so changing Minimum
		// or the steps later doesn't need a rebuild. Decimals is set directly because the level
		// may show fewer than the Decimals property.
		var box = new DragFloatBox {
			CornerRadius = boxCorner,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			[!!DragFloatBox.ValueProperty] = this[!!spec.Value],
			[!DragNumberBoxBase.MinimumProperty] = this[!MinimumProperty],
			[!DragNumberBoxBase.MaximumProperty] = this[!MaximumProperty],
			[!DragNumberBoxBase.DragSensitivityProperty] = this[!DragSensitivityProperty],
			[!DragFloatBox.CoarseStepProperty] = this[!CoarseStepProperty],
			[!DragFloatBox.FineStepProperty] = this[!FineStepProperty]
		};
		if (IsCompact) box.Classes.Add("compact-field");
		if (showUnit) box[!DragNumberBoxBase.UnitProperty] = this[!UnitProperty];
		box.Decimals = decimals;

		var cell = new Grid {
			ColumnDefinitions = {
				new ColumnDefinition(GridLength.Auto),
				new ColumnDefinition(GridLength.Star)
			}
		};
		if (CopyCommand is not null || PasteCommand is not null)
			cell.ContextMenu = BuildClipboardMenu(index, GetValue(spec.Label));
		Grid.SetColumn(chip, 0);
		Grid.SetColumn(box, 1);
		cell.Children.Add(chip);
		cell.Children.Add(box);
		return cell;
	}

	/**
	 * @brief Drops the child (to rebuild at next measure) when Decimals or the clipboard commands change
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == DecimalsProperty) {
			Child = null;
			InvalidateMeasure();
		} else if (change.Property == CopyCommandProperty || change.Property == PasteCommandProperty) {
			ContextMenu = CopyCommand is not null || PasteCommand is not null
				? BuildClipboardMenu(null, "Vector")
				: null;
			Child = null;
			InvalidateMeasure();
		}
	}

	/**
	 * @brief Builds the vector-level menu (null) or a component's menu
	 * @param component  Component index or null
	 * @param label      Component label for "Copy X"
	 * @return The menu
	 */
	private ContextMenu BuildClipboardMenu(int? component, string label) {
		var menu = new ContextMenu();
		if (component is { } index) {
			menu.Items.Add(CommandItem($"Copy {label}", CopyCommandProperty, index));
			menu.Items.Add(CommandItem("Copy Vector", CopyCommandProperty, null));
			menu.Items.Add(new Separator());
			menu.Items.Add(CommandItem("Paste", PasteCommandProperty, index));
		} else {
			menu.Items.Add(CommandItem("Copy Vector", CopyCommandProperty, null));
			menu.Items.Add(CommandItem("Paste", PasteCommandProperty, null));
		}
		AsyncCommandMenu.Attach(menu);
		return menu;
	}

	/**
	 * @brief Makes a menu item from the command currently in @p property
	 * @param header     Item text
	 * @param property   Command property
	 * @param parameter  CommandParameter
	 * @return The item
	 */
	private MenuItem CommandItem(string header, StyledProperty<ICommand?> property, object? parameter) {
		return new MenuItem {
			Header = header,
			Command = GetValue(property),
			CommandParameter = parameter
		};
	}

	/**
	 * @brief Looks up a theme brush, logging a warning if the key is missing
	 * @param key  Resource key
	 * @return The brush or null
	 */
	private static IBrush? Brush(string key) {
		if (Application.Current?.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) == true)
			return r as IBrush;
		Log.Warn($"Brush '{key}' not found in resources");
		return null;
	}

	/**
	 * @brief One step of the compaction ladder
	 * @param ShowUnit Show the unit suffix
	 * @param ThinLabel Replace label chips with 4 px color bars
	 * @param Decimals Decimals to show
	 * @param Vertical Stack components; overrides the other three
	 * @return The level (doxygen reads positional records as functions)
	 */
	private readonly record struct Compaction(bool ShowUnit, bool ThinLabel, int Decimals, bool Vertical);

	/**
	 * @brief What a subclass tells the base about one component
	 * @param Label Styled property holding the label text ("X")
	 * @param ColorKey Brush key for the chip ("Red")
	 * @param Value Float property the DragFloatBox binds two-way to
	 * @return The spec (doxygen reads positional records as functions)
	 */
	protected readonly record struct AxisSpec(
		StyledProperty<string> Label,
		string ColorKey,
		StyledProperty<float> Value);
}
