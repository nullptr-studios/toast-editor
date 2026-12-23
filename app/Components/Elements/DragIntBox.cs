/**
 * @file DragIntBox.cs
 * @author Xein
 * @date 23 Jun 2026
 * @brief Scrubbable integer field
 * @ingroup editor_components
 */

using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data;

namespace editor.Components.Elements;

/**
 * @brief Integer field, same interaction as DragFloatBox with no fraction part and one Step for everything
 *
 * Typed input must be a whole number; "2.5" is rejected rather than rounded.
 *
 * @code{.xml}
 * <elements:DragIntBox Classes="compact-field" Value="{Binding Int}" Minimum="0" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class DragIntBox : DragNumberBoxBase {
	public static readonly StyledProperty<int> ValueProperty =
		AvaloniaProperty.Register<DragIntBox, int>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<int> StepProperty =
		AvaloniaProperty.Register<DragIntBox, int>(nameof(Step), 1);

	public int Value {
		get => GetValue(ValueProperty);
		set => SetValue(ValueProperty, value);
	}

	public int Step {
		get => GetValue(StepProperty);
		set => SetValue(StepProperty, value);
	}

	protected override double CoarseStepAmount => Step;
	protected override double FineStepAmount => Step;

	protected override double GetDouble() {
		return Value;
	}

	/**
	 * @brief Rounds to the nearest int and stores
	 * @param value  New value
	 */
	protected override void SetDouble(double value) {
		Value = (int)Math.Round(value);
	}

	protected override string RawEditText() {
		return Value.ToString(CultureInfo.InvariantCulture);
	}

	/**
	 * @brief Parses an invariant-culture integer
	 * @param text   Typed text
	 * @param value  Result
	 * @return False if it isn't a whole number
	 */
	protected override bool TryParseEdit(string text, out double value) {
		value = 0;
		if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return false;
		value = i;
		return true;
	}

	protected override void RebuildDisplay() {
		var v = Value;
		var integer = Math.Abs((long)v).ToString(CultureInfo.InvariantCulture);
		SetDisplayParts(v < 0 ? "-" : "", integer, "", "");
	}

	/**
	 * @brief Redraws when Value changes
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == ValueProperty) OnValueChanged();
	}
}
