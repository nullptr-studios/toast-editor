/**
 * @file BoolBox.cs
 * @author Xein
 * @date 24 Jun 2026
 * @brief Boolean field: a red checkbox plus "true"/"false", toggled by clicking anywhere on the field
 * @ingroup editor_components
 */

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;

namespace editor.Components.Elements;

/**
 * @brief Boolean field that looks like the other field boxes instead of a bare CheckBox
 *
 * The whole PART_Root border is the hit target; a tap flips Value. The CheckBox inside is
 * display-only (IsHitTestVisible is false) and uses the `Red` accent when checked. Next to it,
 * DisplayText shows "true" or "false" in the monospace field font, matching how the value is
 * written in TOML.
 *
 * Default theme (Resources/BoolBox.axaml): FiraCode Nerd Font 15, min height 34, padding 8, corner
 * radius 6, Bg1 background (Bg2 when disabled). With `compact-field`, CompactStyles.axaml also swaps the
 * CheckBox template for the 16 px rounded square used across the editor.
 *
 * @code{.xml}
 * <elements:BoolBox Classes="compact-field" Value="{Binding Checked}" />
 * @endcode
 * @ingroup editor_components
 */
public sealed class BoolBox : TemplatedControl {
	public static readonly StyledProperty<bool> ValueProperty =
		AvaloniaProperty.Register<BoolBox, bool>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

	public static readonly DirectProperty<BoolBox, string> DisplayTextProperty =
		AvaloniaProperty.RegisterDirect<BoolBox, string>(nameof(DisplayText), o => o.m_displayText);

	private string m_displayText = "false";

	private Control? m_root;

	public bool Value {
		get => GetValue(ValueProperty);
		set => SetValue(ValueProperty, value);
	}

	public string DisplayText => m_displayText;

	protected override Type StyleKeyOverride => typeof(BoolBox);

	/**
	 * @brief Moves the Tapped handler to the new PART_Root
	 * @param e  Template args
	 */
	protected override void OnApplyTemplate(TemplateAppliedEventArgs e) {
		base.OnApplyTemplate(e);
		DetachHandlers();

		m_root = e.NameScope.Find<Control>("PART_Root");
		if (m_root != null) m_root.Tapped += OnRootTapped;

		RebuildDisplay();
	}

	private void DetachHandlers() {
		if (m_root != null) m_root.Tapped -= OnRootTapped;
	}

	/**
	 * @brief Flips Value when enabled
	 * @param sender  PART_Root
	 * @param e       Tap event
	 */
	private void OnRootTapped(object? sender, TappedEventArgs e) {
		if (!IsEnabled) return;
		Value = !Value;
		e.Handled = true;
	}

	private void RebuildDisplay() {
		SetAndRaise(DisplayTextProperty, ref m_displayText, Value ? "true" : "false");
	}

	/**
	 * @brief Refreshes DisplayText when Value changes
	 * @param change  The property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == ValueProperty) RebuildDisplay();
	}
}
