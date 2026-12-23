/**
 * @file SliderBox.cs
 * @author Xein
 * @date 15 Dec 2026
 * @brief Bounded number field drawn as a filled bar
 * @ingroup editor_components
 */

using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace editor.Components.Elements;

// a number between two bounds shown as a filled bar, dragged anywhere to set it and double clicked to type it
/**
 * @brief Slider for a value with real bounds (0..1 by default): a Red fill shows where it sits
 *
 * Unlike DragFloatBox, which drags relative to where you started, pressing anywhere on the bar jumps
 * the value to that point and dragging follows the pointer. Double click types a number. The mouse
 * wheel over the whole part steps by 1, over the decimals by their last digit (0.01 at Decimals 2).
 * Every input path clamps to Minimum..Maximum and, with IsInteger, rounds to whole numbers. If
 * Maximum <= Minimum there's no clamping and the fill stays empty.
 *
 * Use it when the range is meaningful (opacity, volume, a 0..100 percentage). For open-ended numbers
 * use DragFloatBox or DragIntBox.
 *
 * Template parts (Resources/SliderBox.axaml): PART_Root, PART_Fill, PART_Integer, PART_Fraction,
 * PART_Editor. The template shows DisplayInteger and DisplayFraction as separate runs.
 *
 * @code{.xml}
 * <elements:SliderBox Classes="compact-field"
 *                     Minimum="0" Maximum="100" Unit="%"
 *                     Value="{Binding Volume, Mode=TwoWay}" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class SliderBox : TemplatedControl {
	public static readonly StyledProperty<double> ValueProperty =
		AvaloniaProperty.Register<SliderBox, double>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<double> MinimumProperty =
		AvaloniaProperty.Register<SliderBox, double>(nameof(Minimum));

	public static readonly StyledProperty<double> MaximumProperty =
		AvaloniaProperty.Register<SliderBox, double>(nameof(Maximum), 1.0);

	public static readonly StyledProperty<bool> IsIntegerProperty =
		AvaloniaProperty.Register<SliderBox, bool>(nameof(IsInteger));

	public static readonly StyledProperty<int> DecimalsProperty =
		AvaloniaProperty.Register<SliderBox, int>(nameof(Decimals), 2);

	public static readonly StyledProperty<string?> UnitProperty =
		AvaloniaProperty.Register<SliderBox, string?>(nameof(Unit));

	public static readonly DirectProperty<SliderBox, string> DisplayIntegerProperty =
		AvaloniaProperty.RegisterDirect<SliderBox, string>(nameof(DisplayInteger), o => o.m_displayInteger);

	public static readonly DirectProperty<SliderBox, string> DisplayFractionProperty =
		AvaloniaProperty.RegisterDirect<SliderBox, string>(nameof(DisplayFraction), o => o.m_displayFraction);

	public static readonly DirectProperty<SliderBox, bool> IsEditingProperty =
		AvaloniaProperty.RegisterDirect<SliderBox, bool>(nameof(IsEditing), o => o.m_isEditing);

	private string m_displayInteger = "0";
	private string m_displayFraction = "";
	private bool m_isEditing;
	private bool m_dragging;
	private Control? m_root;
	private Control? m_fill;
	private Control? m_integerRegion;
	private Control? m_fractionRegion;
	private TextBox? m_editor;

	public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
	public double Minimum { get => GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
	public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
	public bool IsInteger { get => GetValue(IsIntegerProperty); set => SetValue(IsIntegerProperty, value); }
	public int Decimals { get => GetValue(DecimalsProperty); set => SetValue(DecimalsProperty, value); }
	public string? Unit { get => GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
	public string DisplayInteger => m_displayInteger;
	public string DisplayFraction => m_displayFraction;

	public bool IsEditing {
		get => m_isEditing;
		private set => SetAndRaise(IsEditingProperty, ref m_isEditing, value);
	}

	protected override Type StyleKeyOverride => typeof(SliderBox);

	private double Fraction => Maximum > Minimum ? Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0.0, 1.0) : 0.0;

	/**
	 * @brief Finds the parts, hooks pointer, wheel and editor events, and draws the value
	 * @param e  Template arguments
	 */
	protected override void OnApplyTemplate(TemplateAppliedEventArgs e) {
		base.OnApplyTemplate(e);
		DetachHandlers();

		m_root = e.NameScope.Find<Control>("PART_Root");
		m_fill = e.NameScope.Find<Control>("PART_Fill");
		m_editor = e.NameScope.Find<TextBox>("PART_Editor");
		m_integerRegion = e.NameScope.Find<Control>("PART_Integer");
		m_fractionRegion = e.NameScope.Find<Control>("PART_Fraction");

		if (m_root != null) {
			m_root.PointerPressed += OnPressed;
			m_root.PointerMoved += OnMoved;
			m_root.PointerReleased += OnReleased;
			m_root.DoubleTapped += OnDoubleTapped;
			m_root.SizeChanged += OnRootSizeChanged;
		}

		if (m_integerRegion != null) m_integerRegion.PointerWheelChanged += OnIntegerWheel;
		if (m_fractionRegion != null) m_fractionRegion.PointerWheelChanged += OnFractionWheel;

		if (m_editor != null) {
			m_editor.KeyDown += OnEditorKeyDown;
			m_editor.LostFocus += OnEditorLostFocus;
		}

		RebuildDisplay();
	}

	private void DetachHandlers() {
		if (m_root != null) {
			m_root.PointerPressed -= OnPressed;
			m_root.PointerMoved -= OnMoved;
			m_root.PointerReleased -= OnReleased;
			m_root.DoubleTapped -= OnDoubleTapped;
			m_root.SizeChanged -= OnRootSizeChanged;
		}

		if (m_integerRegion != null) m_integerRegion.PointerWheelChanged -= OnIntegerWheel;
		if (m_fractionRegion != null) m_fractionRegion.PointerWheelChanged -= OnFractionWheel;

		if (m_editor != null) {
			m_editor.KeyDown -= OnEditorKeyDown;
			m_editor.LostFocus -= OnEditorLostFocus;
		}
	}

	/**
	 * @brief Resizes the fill with the bar
	 * @param sender  PART_Root
	 * @param e       Unused
	 */
	private void OnRootSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateFill();

	/**
	 * @brief Left press: capture the pointer and jump to the pressed point
	 * @param sender  PART_Root
	 * @param e       Pointer arguments
	 */
	private void OnPressed(object? sender, PointerPressedEventArgs e) {
		if (!IsEnabled || IsEditing || m_root is null) return;
		if (!e.GetCurrentPoint(m_root).Properties.IsLeftButtonPressed) return;
		m_dragging = true;
		e.Pointer.Capture(m_root);
		SetFromPointer(e);
		e.Handled = true;
	}

	/**
	 * @brief Follows the pointer while dragging
	 * @param sender  PART_Root
	 * @param e       Pointer arguments
	 */
	private void OnMoved(object? sender, PointerEventArgs e) {
		if (!m_dragging) return;
		SetFromPointer(e);
	}

	/**
	 * @brief Ends the drag and releases capture
	 * @param sender  PART_Root
	 * @param e       Pointer arguments
	 */
	private void OnReleased(object? sender, PointerReleasedEventArgs e) {
		if (!m_dragging) return;
		m_dragging = false;
		e.Pointer.Capture(null);
		e.Handled = true;
	}

	// like the drag boxes the whole part steps by one and the decimals by their last digit
	/**
	 * @brief Wheel over the whole part: step 1
	 * @param sender  PART_Integer
	 * @param e       Wheel arguments
	 */
	private void OnIntegerWheel(object? sender, PointerWheelEventArgs e) => Scroll(e, 1.0);

	/**
	 * @brief Wheel over the decimals: step 10^-Decimals
	 * @param sender  PART_Fraction
	 * @param e       Wheel arguments
	 */
	private void OnFractionWheel(object? sender, PointerWheelEventArgs e) => Scroll(e, Math.Pow(10, -Math.Max(0, Decimals)));

	/**
	 * @brief Steps the value one notch in the wheel's direction, rounding off float drift
	 * @param e     Wheel arguments
	 * @param step  Amount per notch
	 */
	private void Scroll(PointerWheelEventArgs e, double step) {
		if (!IsEnabled || IsEditing) return;
		var direction = Math.Sign(e.Delta.Y);
		if (direction == 0) return;
		var next = Value + (direction * step);
		if (!IsInteger) next = Math.Round(next, Math.Max(0, Decimals));
		Value = Snap(next);
		e.Handled = true;
	}

	/**
	 * @brief Opens the text editor with the formatted value selected
	 * @param sender  PART_Root
	 * @param e       Tap arguments
	 */
	private void OnDoubleTapped(object? sender, TappedEventArgs e) {
		if (!IsEnabled || m_editor is null) return;
		IsEditing = true;
		m_editor.Text = Format(Value);
		Dispatcher.UIThread.Post(() => {
			m_editor.Focus();
			m_editor.SelectAll();
		});
		e.Handled = true;
	}

	/**
	 * @brief Maps the pointer's x across the bar to a value
	 * @param e  Pointer arguments
	 */
	private void SetFromPointer(PointerEventArgs e) {
		if (m_root is null || m_root.Bounds.Width <= 0) return;
		var fraction = Math.Clamp(e.GetPosition(m_root).X / m_root.Bounds.Width, 0.0, 1.0);
		Value = Snap(Minimum + (fraction * (Maximum - Minimum)));
	}

	// integers land on whole units, everything stays inside the bounds
	/**
	 * @param value  Candidate value
	 * @return Rounded if IsInteger and clamped when the range is valid
	 */
	private double Snap(double value) {
		if (IsInteger) value = Math.Round(value);
		return Maximum > Minimum ? Math.Clamp(value, Minimum, Maximum) : value;
	}

	/**
	 * @param value  Value to show
	 * @return Invariant-culture text with Decimals places, or none if IsInteger
	 */
	private string Format(double value) =>
		IsInteger ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture) : value.ToString("F" + Math.Max(0, Decimals), CultureInfo.InvariantCulture);

	private void CommitEdit() {
		if (!IsEditing) return;
		if (m_editor != null && double.TryParse(m_editor.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var typed)) Value = Snap(typed);
		IsEditing = false;
	}

	/**
	 * @brief Enter commits, Escape cancels
	 * @param sender  PART_Editor
	 * @param e       Key arguments
	 */
	private void OnEditorKeyDown(object? sender, KeyEventArgs e) {
		switch (e.Key) {
			case Key.Enter:
				CommitEdit();
				e.Handled = true;
				break;
			case Key.Escape:
				IsEditing = false;
				e.Handled = true;
				break;
		}
	}

	/**
	 * @brief Commits when focus leaves
	 * @param sender  PART_Editor
	 * @param e       Unused
	 */
	private void OnEditorLostFocus(object? sender, RoutedEventArgs e) => CommitEdit();

	private void UpdateFill() {
		if (m_fill is null || m_root is null) return;
		m_fill.Width = Fraction * m_root.Bounds.Width;
	}

	private void RebuildDisplay() {
		var text = Format(Value);
		var point = text.IndexOf('.');
		var integer = point < 0 ? text : text[..point];
		var fraction = point < 0 ? "" : text[point..];
		// the unit rides on the last part so it scrolls with it
		if (!string.IsNullOrEmpty(Unit)) {
			if (point < 0) integer += " " + Unit;
			else fraction += " " + Unit;
		}
		SetAndRaise(DisplayIntegerProperty, ref m_displayInteger, integer);
		SetAndRaise(DisplayFractionProperty, ref m_displayFraction, fraction);
		UpdateFill();
	}

	/**
	 * @brief Redraws when anything shown changes; doesn't clamp: a bound value outside the range shows as is
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == ValueProperty || change.Property == MinimumProperty || change.Property == MaximumProperty ||
		    change.Property == IsIntegerProperty || change.Property == DecimalsProperty || change.Property == UnitProperty) {
			RebuildDisplay();
		}
	}
}
