/**
 * @file DragNumberBoxBase.cs
 * @author Xein
 * @date 23 Jun 2026
 * @brief Base for the scrubbable number fields: drag, scroll or click to type.
 * @ingroup editor_components
 */

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace editor.Components.Elements;

/**
 * @brief Number field you edit by dragging sideways, scrolling, or clicking and typing
 *
 * The value is shown right-aligned as sign, integer part, a smaller point-and-digits part, and an
 * optional muted unit ("km", "deg"). The integer and fraction parts are separate hit regions:
 * dragging or scrolling the integer moves by the coarse step, the fraction by the fine step. One step
 * per DragSensitivity pixels (default 4), computed from the value at press time, so a drag back to
 * the start point restores the original value exactly.
 *
 * A press that moves less than 3 px, or a tap anywhere on the field, swaps in PART_Editor, a TextBox
 * with the raw value selected. Enter or losing focus commits, Escape cancels. Input that doesn't parse
 * is dropped and the old value stays. Typed and dragged values are both clamped to Minimum..Maximum
 * (ignored if Minimum > Maximum).
 *
 * Subclasses supply the value type: DragFloatBox and DragIntBox, and DragVectorBoxBase reuses the
 * same ideas for vectors. To add your own (a double, a fixed-point type), override the abstract members
 * and call OnValueChanged() whenever your value property changes.
 *
 * Default theme (Resources/DragNumberBox.axaml): FiraCode Nerd Font 15, min height 34, padding 8,
 * radius 6, Bg1 background, Bg3 hover highlight on the part under the pointer, Red edit border.
 * Use `compact-field` in panels.
 * @ingroup editor_components
 */
public abstract class DragNumberBoxBase : TemplatedControl {
	private const double DragThreshold = 3.0;

	public static readonly StyledProperty<string?> UnitProperty =
		AvaloniaProperty.Register<DragNumberBoxBase, string?>(nameof(Unit));

	public static readonly StyledProperty<double> MinimumProperty =
		AvaloniaProperty.Register<DragNumberBoxBase, double>(nameof(Minimum), double.NegativeInfinity);

	public static readonly StyledProperty<double> MaximumProperty =
		AvaloniaProperty.Register<DragNumberBoxBase, double>(nameof(Maximum), double.PositiveInfinity);

	public static readonly StyledProperty<double> DragSensitivityProperty =
		AvaloniaProperty.Register<DragNumberBoxBase, double>(nameof(DragSensitivity), 4.0);

	public static readonly StyledProperty<IBrush?> EditBorderBrushProperty =
		AvaloniaProperty.Register<DragNumberBoxBase, IBrush?>(nameof(EditBorderBrush));

	public static readonly DirectProperty<DragNumberBoxBase, bool> IsEditingProperty =
		AvaloniaProperty.RegisterDirect<DragNumberBoxBase, bool>(nameof(IsEditing), o => o.m_isEditing);

	public static readonly DirectProperty<DragNumberBoxBase, string> DisplaySignProperty =
		AvaloniaProperty.RegisterDirect<DragNumberBoxBase, string>(nameof(DisplaySign), o => o.m_displaySign);

	public static readonly DirectProperty<DragNumberBoxBase, string> DisplayIntegerProperty =
		AvaloniaProperty.RegisterDirect<DragNumberBoxBase, string>(nameof(DisplayInteger), o => o.m_displayInteger);

	public static readonly DirectProperty<DragNumberBoxBase, string> DisplayPointProperty =
		AvaloniaProperty.RegisterDirect<DragNumberBoxBase, string>(nameof(DisplayPoint), o => o.m_displayPoint);

	public static readonly DirectProperty<DragNumberBoxBase, string> DisplayDigitsProperty =
		AvaloniaProperty.RegisterDirect<DragNumberBoxBase, string>(nameof(DisplayDigits), o => o.m_displayDigits);

	private string m_displayDigits = "";

	private string m_displayInteger = "0";

	private string m_displayPoint = "";

	private string m_displaySign = "";
	private bool m_dragFine;
	private bool m_dragMoved;
	private double m_dragStartValue;
	private double m_dragStartX;
	private bool m_dragging;
	private TextBox? m_editor;
	private Control? m_fractionRegion;
	private Control? m_integerRegion;

	private bool m_isEditing;

	private Control? m_root;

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

	public double DragSensitivity {
		get => GetValue(DragSensitivityProperty);
		set => SetValue(DragSensitivityProperty, value);
	}

	public IBrush? EditBorderBrush {
		get => GetValue(EditBorderBrushProperty);
		set => SetValue(EditBorderBrushProperty, value);
	}

	public bool IsEditing {
		get => m_isEditing;
		private set => SetAndRaise(IsEditingProperty, ref m_isEditing, value);
	}

	public string DisplaySign => m_displaySign;
	public string DisplayInteger => m_displayInteger;
	public string DisplayPoint => m_displayPoint;
	public string DisplayDigits => m_displayDigits;

	protected override Type StyleKeyOverride => typeof(DragNumberBoxBase);

	protected abstract double CoarseStepAmount { get; }

	protected abstract double FineStepAmount { get; }

	protected abstract double GetDouble();

	/**
	 * @brief Stores a new value, converting and rounding as the type needs
	 * @param value  Already clamped
	 */
	protected abstract void SetDouble(double value);

	protected abstract string RawEditText();

	/**
	 * @brief Parses typed text
	 * @param text   Editor contents
	 * @param value  Parsed value
	 * @return False to reject and keep the old value
	 */
	protected abstract bool TryParseEdit(string text, out double value);
	protected abstract void RebuildDisplay();

	/**
	 * @brief Clamps to Minimum..Maximum, or returns @p value unchanged if the range is inverted
	 * @param value  Proposed value
	 * @return Clamped value
	 */
	protected double ClampDrag(double value) {
		var min = Minimum;
		var max = Maximum;
		if (min > max) return value;
		return Math.Clamp(value, min, max);
	}

	/**
	 * @brief Updates the four display strings the template binds to
	 * @param sign     "-" or ""
	 * @param integer  Integer digits
	 * @param point    "." or ""
	 * @param digits   Fraction digits
	 */
	protected void SetDisplayParts(string sign, string integer, string point, string digits) {
		SetAndRaise(DisplaySignProperty, ref m_displaySign, sign);
		SetAndRaise(DisplayIntegerProperty, ref m_displayInteger, integer);
		SetAndRaise(DisplayPointProperty, ref m_displayPoint, point);
		SetAndRaise(DisplayDigitsProperty, ref m_displayDigits, digits);
	}

	protected void OnValueChanged() {
		RebuildDisplay();
	}

	/**
	 * @brief Finds PART_Root, PART_Integer, PART_Fraction and PART_Editor and moves all handlers onto them
	 * @param e  Template args
	 */
	protected override void OnApplyTemplate(TemplateAppliedEventArgs e) {
		base.OnApplyTemplate(e);
		DetachHandlers();

		m_root = e.NameScope.Find<Control>("PART_Root");
		m_integerRegion = e.NameScope.Find<Control>("PART_Integer");
		m_fractionRegion = e.NameScope.Find<Control>("PART_Fraction");
		m_editor = e.NameScope.Find<TextBox>("PART_Editor");

		if (m_root != null)
			m_root.Tapped += OnRootTapped;

		if (m_integerRegion != null) {
			m_integerRegion.PointerPressed += OnIntegerPressed;
			m_integerRegion.PointerMoved += OnDragMoved;
			m_integerRegion.PointerReleased += OnDragReleased;
			m_integerRegion.PointerWheelChanged += OnIntegerWheel;
		}

		if (m_fractionRegion != null) {
			m_fractionRegion.PointerPressed += OnFractionPressed;
			m_fractionRegion.PointerMoved += OnDragMoved;
			m_fractionRegion.PointerReleased += OnDragReleased;
			m_fractionRegion.PointerWheelChanged += OnFractionWheel;
		}

		if (m_editor != null) {
			m_editor.KeyDown += OnEditorKeyDown;
			m_editor.LostFocus += OnEditorLostFocus;
		}

		RebuildDisplay();
	}

	private void DetachHandlers() {
		if (m_root != null)
			m_root.Tapped -= OnRootTapped;

		if (m_integerRegion != null) {
			m_integerRegion.PointerPressed -= OnIntegerPressed;
			m_integerRegion.PointerMoved -= OnDragMoved;
			m_integerRegion.PointerReleased -= OnDragReleased;
			m_integerRegion.PointerWheelChanged -= OnIntegerWheel;
		}

		if (m_fractionRegion != null) {
			m_fractionRegion.PointerPressed -= OnFractionPressed;
			m_fractionRegion.PointerMoved -= OnDragMoved;
			m_fractionRegion.PointerReleased -= OnDragReleased;
			m_fractionRegion.PointerWheelChanged -= OnFractionWheel;
		}

		if (m_editor != null) {
			m_editor.KeyDown -= OnEditorKeyDown;
			m_editor.LostFocus -= OnEditorLostFocus;
		}
	}

	/**
	 * @brief Starts a coarse drag
	 * @param sender  PART_Integer
	 * @param e       Press event
	 */
	private void OnIntegerPressed(object? sender, PointerPressedEventArgs e) {
		BeginDrag(sender, e, false);
	}

	/**
	 * @brief Starts a fine drag
	 * @param sender  PART_Fraction
	 * @param e       Press event
	 */
	private void OnFractionPressed(object? sender, PointerPressedEventArgs e) {
		BeginDrag(sender, e, true);
	}

	/**
	 * @brief A tap outside the number parts starts typing
	 * @param sender  PART_Root
	 * @param e       Tap event
	 */
	private void OnRootTapped(object? sender, TappedEventArgs e) {
		if (!IsEnabled || IsEditing) return;
		BeginEdit();
		e.Handled = true;
	}

	/**
	 * @brief Records the start value and captures the pointer on the pressed region
	 * @param sender  Region
	 * @param e       Press event
	 * @param fine    True for the fraction region
	 */
	private void BeginDrag(object? sender, PointerPressedEventArgs e, bool fine) {
		if (!IsEnabled) return;
		if (IsEditing) {
			// the second click of a double-click lands here while the text box is opening; left alone it took
			// focus from the box, which committed and closed it before anything was typed
			m_editor?.Focus();
			m_editor?.SelectAll();
			e.Handled = true;
			return;
		}
		if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

		m_dragging = true;
		m_dragFine = fine;
		m_dragMoved = false;
		m_dragStartX = e.GetPosition(this).X;
		m_dragStartValue = GetDouble();
		if (sender is IInputElement element) e.Pointer.Capture(element);
		e.Handled = true;
	}

	/**
	 * @brief Sets start value + round(dx / DragSensitivity) steps, clamped
	 * @param sender  Region
	 * @param e       Move event
	 */
	private void OnDragMoved(object? sender, PointerEventArgs e) {
		if (!m_dragging) return;

		var dx = e.GetPosition(this).X - m_dragStartX;
		if (!m_dragMoved && Math.Abs(dx) < DragThreshold) return;
		m_dragMoved = true;

		var step = m_dragFine ? FineStepAmount : CoarseStepAmount;
		var ticks = Math.Round(dx / DragSensitivity);
		SetDouble(ClampDrag(m_dragStartValue + ticks * step));
	}

	/**
	 * @brief Ends the drag, or starts typing if the pointer never passed the threshold
	 * @param sender  Region
	 * @param e       Release event
	 */
	private void OnDragReleased(object? sender, PointerReleasedEventArgs e) {
		if (!m_dragging) return;
		m_dragging = false;
		e.Pointer.Capture(null);
		if (!m_dragMoved) BeginEdit();
		e.Handled = true;
	}

	/**
	 * @brief Scrolls by the coarse step
	 * @param sender  PART_Integer
	 * @param e       Wheel event
	 */
	private void OnIntegerWheel(object? sender, PointerWheelEventArgs e) {
		Scroll(e, false);
	}

	/**
	 * @brief Scrolls by the fine step
	 * @param sender  PART_Fraction
	 * @param e       Wheel event
	 */
	private void OnFractionWheel(object? sender, PointerWheelEventArgs e) {
		Scroll(e, true);
	}

	/**
	 * @brief Moves one step per wheel event in the wheel's direction
	 * @param e     Wheel event
	 * @param fine  Use the fine step
	 */
	private void Scroll(PointerWheelEventArgs e, bool fine) {
		if (!IsEnabled || IsEditing) return;
		var dir = Math.Sign(e.Delta.Y);
		if (dir == 0) return;

		var step = fine ? FineStepAmount : CoarseStepAmount;
		SetDouble(ClampDrag(GetDouble() + dir * step));
		e.Handled = true;
	}

	private void BeginEdit() {
		if (!IsEnabled || m_editor == null) return;
		IsEditing = true;
		m_editor.Text = RawEditText();
		Dispatcher.UIThread.Post(() => {
			m_editor.Focus();
			m_editor.SelectAll();
		});
	}

	private void CommitEdit() {
		if (!IsEditing) return;
		if (m_editor != null && TryParseEdit(m_editor.Text ?? "", out var value)) SetDouble(ClampDrag(value));
		IsEditing = false;
	}

	private void CancelEdit() {
		if (!IsEditing) return;
		IsEditing = false;
	}

	/**
	 * @brief Enter commits, Escape cancels
	 * @param sender  PART_Editor
	 * @param e       Key event
	 */
	private void OnEditorKeyDown(object? sender, KeyEventArgs e) {
		switch (e.Key) {
			case Key.Enter:
				CommitEdit();
				e.Handled = true;
				break;
			case Key.Escape:
				CancelEdit();
				e.Handled = true;
				break;
		}
	}

	/**
	 * @brief Clicking elsewhere commits, like Enter
	 * @param sender  PART_Editor
	 * @param e       Event args
	 */
	private void OnEditorLostFocus(object? sender, RoutedEventArgs e) {
		CommitEdit();
	}
}
