/**
 * @file DragFloatBox.cs
 * @author Xein
 * @date 23 Jun 2026
 * @brief Scrubbable float field
 * @ingroup editor_components
 */

using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data;

namespace editor.Components.Elements;

/**
 * @brief Float field: drag the integer part by 1, the decimals by 0.001, or click to type
 *
 * Shows Decimals digits (3 by default). Typed text is parsed with the invariant culture, so use a dot.
 * Behavior is in DragNumberBoxBase.
 *
 * @code{.xml}
 * <elements:DragFloatBox Classes="compact-field"
 *                        Value="{Binding Float}"
 *                        Minimum="0"
 *                        Unit="m" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class DragFloatBox : DragNumberBoxBase {
	public static readonly StyledProperty<float> ValueProperty =
		AvaloniaProperty.Register<DragFloatBox, float>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<int> DecimalsProperty =
		AvaloniaProperty.Register<DragFloatBox, int>(nameof(Decimals), 3);

	public static readonly StyledProperty<float> CoarseStepProperty =
		AvaloniaProperty.Register<DragFloatBox, float>(nameof(CoarseStep), 1f);

	public static readonly StyledProperty<float> FineStepProperty =
		AvaloniaProperty.Register<DragFloatBox, float>(nameof(FineStep), 0.001f);

	public float Value {
		get => GetValue(ValueProperty);
		set => SetValue(ValueProperty, value);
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

	protected override double CoarseStepAmount => CoarseStep;
	protected override double FineStepAmount => FineStep;

	protected override double GetDouble() {
		return Value;
	}

	/**
	 * @brief Narrows to float and stores
	 * @param value  New value
	 */
	protected override void SetDouble(double value) {
		Value = (float)value;
	}

	protected override string RawEditText() {
		return Value.ToString(CultureInfo.InvariantCulture);
	}

	/**
	 * @brief Parses an invariant-culture float
	 * @param text   Typed text
	 * @param value  Result
	 * @return False if it doesn't parse
	 */
	protected override bool TryParseEdit(string text, out double value) {
		value = 0;
		if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) return false;
		value = f;
		return true;
	}

	protected override void RebuildDisplay() {
		var v = Value;
		var decimals = Math.Max(0, Decimals);
		var negative = v < 0f;
		var magnitude = Math.Abs((double)v);

		var formatted = magnitude.ToString("F" + decimals, CultureInfo.InvariantCulture);
		var dot = formatted.IndexOf('.');

		string integer, digits;
		if (dot >= 0) {
			integer = formatted[..dot];
			digits = formatted[(dot + 1)..];
		} else {
			integer = formatted;
			digits = "";
		}

		SetDisplayParts(negative ? "-" : "", integer, decimals > 0 ? "." : "", digits);
	}

	/**
	 * @brief Redraws on Value or Decimals changes
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == ValueProperty || change.Property == DecimalsProperty) OnValueChanged();
	}
}
