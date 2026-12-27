/**
 * @file ColorPickerView.axaml.cs
 * @author Xein
 * @date 24 Dec 2026
 * @brief Color picker UI element
 * @ingroup editor_components
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using editor.Assets;
using editor.Tools;
using Lucide.Avalonia;

namespace editor.Components.Elements;

public partial class ColorPickerView : ToolView {
	private const double DefaultIntensityMaximum = 10;

	private const double EchoTolerance = 1e-5;

	public static readonly StyledProperty<Color> ColorProperty =
		AvaloniaProperty.Register<ColorPickerView, Color>(nameof(Color), Colors.White, defaultBindingMode: BindingMode.TwoWay);

	public static readonly StyledProperty<bool> HasAlphaProperty =
		AvaloniaProperty.Register<ColorPickerView, bool>(nameof(HasAlpha), true);

	public static readonly StyledProperty<double> MaximumProperty =
		AvaloniaProperty.Register<ColorPickerView, double>(nameof(Maximum), double.PositiveInfinity);

	private readonly List<(Button Button, Color Color)> m_swatches = [];

	private (double R, double G, double B, double A) m_original = (1, 1, 1, 1);
	private bool m_edited;
	private bool m_loading;
	private bool m_refreshing;
	private bool m_pointerDown;

	public ColorPickerView() {
		InitializeComponent();
		Checker.Background = CheckerBrush.Instance;

		foreach (var surface in new ColorSurface[] { TrackR, TrackG, TrackB, TrackA, TrackL, Disc, Plane }) surface.Model = Model;
		BuildPalette();

		Field(BoxR, 0, 1, 3, 0.1f, 0.01f, v => Model.SetRgb(v, Model.G, Model.B));
		Field(BoxG, 0, 1, 3, 0.1f, 0.01f, v => Model.SetRgb(Model.R, v, Model.B));
		Field(BoxB, 0, 1, 3, 0.1f, 0.01f, v => Model.SetRgb(Model.R, Model.G, v));
		Field(BoxH, 0, 360, 1, 1, 0.1f, v => Model.SetHsv(v, Model.S, Model.V));
		Field(BoxS, 0, 1, 3, 0.1f, 0.01f, v => Model.SetHsv(Model.H, v, Model.V));
		Field(BoxV, 0, 1, 3, 0.1f, 0.01f, v => Model.SetHsv(Model.H, Model.S, v));
		Field(BoxL, 0, 100, 1, 1, 0.1f, Model.SetLightness);
		Field(BoxLabA, -128, 128, 1, 1, 0.1f, v => Model.SetLab(Model.L, v, Model.LabB));
		Field(BoxLabB, -128, 128, 1, 1, 0.1f, v => Model.SetLab(Model.L, Model.LabA, v));
		foreach (var box in new[] { BoxA, BoxHsvA, BoxAlphaLab }) Field(box, 0, 1, 3, 0.1f, 0.01f, Model.SetAlpha);

		IntensitySlider.PropertyChanged += (_, e) => {
			if (e.Property == SliderBox.ValueProperty && !m_refreshing) Model.SetIntensity(IntensitySlider.Value);
		};

		OldColor.Click += (_, _) => Model.Load(m_original.R, m_original.G, m_original.B, m_original.A);
		CopyHex.Click += OnCopyHex;
		Hex.KeyDown += OnHexKeyDown;
		Hex.LostFocus += (_, _) => CommitHex();
		Hex.TextChanged += (_, _) => HexError.IsVisible = false;

		// controls inside mark these handled
		AddHandler(PointerPressedEvent, (_, _) => m_pointerDown = true, RoutingStrategies.Tunnel, true);
		AddHandler(PointerReleasedEvent, (_, _) => m_pointerDown = false, RoutingStrategies.Tunnel, true);
		AddHandler(PointerCaptureLostEvent, (_, _) => m_pointerDown = false, RoutingStrategies.Bubble, true);

		Model.Changed += OnModelChanged;
		UpdateOptions();
		Refresh();
	}

	public event Action? Edited;

	public PickedColor Model { get; } = new();

	public Color Color { get => GetValue(ColorProperty); set => SetValue(ColorProperty, value); }

	public bool HasAlpha { get => GetValue(HasAlphaProperty); set => SetValue(HasAlphaProperty, value); }

	public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

	/**
	 * @brief Shows a field's value without raising Edited
	 *
	 * Safe to call whenever the field changes: it's ignored during a drag and when the value is the
	 * one the picker just wrote, so an echo can't fight the pointer or lose the hue of a grey.
	 * @param r      Red, may be above 1
	 * @param g      Green
	 * @param b      Blue
	 * @param alpha  Alpha in 0..1
	 */
	public void Load(double r, double g, double b, double alpha) {
		if (m_pointerDown && m_edited) return;
		var scale = Model.Intensity;
		var same = Near(r, Model.R * scale) && Near(g, Model.G * scale) && Near(b, Model.B * scale) && Near(alpha, Model.Alpha);
		if (!same) {
			m_loading = true;
			Model.Load(r, g, b, alpha);
			m_loading = false;
		}

		if (!m_edited) SetOriginal();

		bool Near(double x, double y) => Math.Abs(x - y) <= EchoTolerance * scale;
	}

	/**
	 * @brief The picker opened: this color is the one to compare with and go back to
	 * @param e  Attachment args
	 */
	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
		base.OnAttachedToVisualTree(e);
		m_edited = false;
		m_pointerDown = false;
		SetOriginal();
		UpdateOptions();
		Refresh();
	}

	/**
	 * @param change  Property change
	 */
	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
		base.OnPropertyChanged(change);
		if (change.Property == ColorProperty) {
			if (!m_refreshing) Load(Color.R / 255.0, Color.G / 255.0, Color.B / 255.0, Color.A / 255.0);
		} else if (change.Property == HasAlphaProperty || change.Property == MaximumProperty) {
			UpdateOptions();
			Refresh();
		}
	}

	private void SetOriginal() {
		m_original = (Model.R * Model.Intensity, Model.G * Model.Intensity, Model.B * Model.Intensity, Model.Alpha);
		OldColor.Background = new SolidColorBrush(ShownColor());
	}

	private void OnModelChanged() {
		if (!m_loading) m_edited = true;
		Refresh();
		if (!m_loading) Edited?.Invoke();
	}

	private void UpdateOptions() {
		RgbTab.Header = HasAlpha ? "RGBA" : "RGB";
		HsvTab.Header = HasAlpha ? "HSVA" : "HSV";
		foreach (var part in new Control[] { RgbAlpha, HsvAlpha, LabAlpha }) part.IsVisible = HasAlpha;
		Hex.MaxLength = HasAlpha ? 9 : 7;
		IntensityRow.IsVisible = Maximum > 1;
	}

	/**
	 * @brief Sets up a number box that edits the model
	 * @param box       Box
	 * @param minimum   Lowest value
	 * @param maximum   Highest value
	 * @param decimals  Digits shown
	 * @param coarse    Drag step on the whole part
	 * @param fine      Drag step on the decimals
	 * @param write     Stores the value in the model
	 */
	private void Field(DragFloatBox box, double minimum, double maximum, int decimals, float coarse, float fine, Action<double> write) {
		(box.Minimum, box.Maximum, box.Decimals) = (minimum, maximum, decimals);
		(box.CoarseStep, box.FineStep) = (coarse, fine);
		box.PropertyChanged += (_, e) => {
			if (e.Property != DragFloatBox.ValueProperty || m_refreshing) return;
			if (float.IsFinite(box.Value)) write(box.Value);
			else Refresh();
		};
	}

	private void BuildPalette() {
		Row(EditorColorPalette.Hues);
		Row(EditorColorPalette.Hues.Select(hue => "Dark" + hue));
		Row(EditorColorPalette.Hues.Select(hue => "Bright" + hue));
		Row(EditorColorPalette.Neutrals);

		void Row(IEnumerable<string> keys) {
			var row = new SpanPanel { Columns = EditorColorPalette.Hues.Length, Spacing = 6 };
			foreach (var key in keys) {
				var color = EditorColorPalette.Resolve(key);
				var swatch = new Button { Background = new SolidColorBrush(color) };
				swatch.Classes.Add("swatch");
				swatch.Classes.Set("neutral", keys == EditorColorPalette.Neutrals);
				ToolTip.SetTip(swatch, key);
				swatch.Click += (_, _) => Model.SetRgb(color.R / 255.0, color.G / 255.0, color.B / 255.0);
				m_swatches.Add((swatch, color));
				row.Children.Add(swatch);
			}

			PaletteRows.Children.Add(row);
		}
	}

	private Color ShownColor() => new(
		HasAlpha ? ColorMath.ToByte(Model.Alpha) : (byte)255,
		ColorMath.ToByte(Model.R), ColorMath.ToByte(Model.G), ColorMath.ToByte(Model.B));

	private void Refresh() {
		if (m_refreshing) return;
		m_refreshing = true;

		var shown = ShownColor();
		NewColor.Background = new SolidColorBrush(shown);
		SetCurrentValue(ColorProperty, shown);

		FloatR.Text = Number(Model.R * Model.Intensity, 3);
		FloatG.Text = Number(Model.G * Model.Intensity, 3);
		FloatB.Text = Number(Model.B * Model.Intensity, 3);
		(ByteR.Text, ByteG.Text, ByteB.Text) = (Number(shown.R, 0), Number(shown.G, 0), Number(shown.B, 0));
		ValueH.Text = Number(Model.H, 0) + "°";
		ValueS.Text = Number(Model.S * 100, 0) + "%";
		ValueV.Text = Number(Model.V * 100, 0) + "%";
		ValueL.Text = Number(Model.L, 1);
		ValueLabA.Text = Number(Model.LabA, 1);
		ValueLabB.Text = Number(Model.LabB, 1);

		Hex.Text = ColorMath.FormatHex(Model.R, Model.G, Model.B, HasAlpha ? Model.Alpha : null);
		HexError.IsVisible = false;

		(BoxR.Value, BoxG.Value, BoxB.Value) = ((float)Model.R, (float)Model.G, (float)Model.B);
		(BoxH.Value, BoxS.Value, BoxV.Value) = ((float)Model.H, (float)Model.S, (float)Model.V);
		(BoxL.Value, BoxLabA.Value, BoxLabB.Value) = ((float)Model.L, (float)Model.LabA, (float)Model.LabB);
		foreach (var box in new[] { BoxA, BoxHsvA, BoxAlphaLab }) box.Value = (float)Model.Alpha;

		IntensitySlider.Maximum = double.IsFinite(Maximum) ? Maximum : Math.Max(DefaultIntensityMaximum, Math.Max(IntensitySlider.Maximum, Model.Intensity));
		IntensitySlider.Value = Model.Intensity;

		foreach (var (button, color) in m_swatches)
			button.Classes.Set("selected", (color.R, color.G, color.B) == (shown.R, shown.G, shown.B));

		m_refreshing = false;
	}

	/**
	 * @param value     Number to show
	 * @param decimals  Digits after the point
	 * @return Invariant-culture text, never "-0"
	 */
	private static string Number(double value, int decimals) =>
		(Math.Round(value, decimals) + 0.0).ToString("F" + decimals, CultureInfo.InvariantCulture);

	/**
	 * @brief Enter applies the hex text, Escape puts the current one back
	 * @param sender  Hex box
	 * @param e       Key event
	 */
	private void OnHexKeyDown(object? sender, KeyEventArgs e) {
		if (e.Key == Key.Enter) CommitHex();
		else if (e.Key == Key.Escape) Refresh();
		else return;
		Hex.SelectAll();
		e.Handled = true;
	}

	private void CommitHex() {
		var current = ColorMath.FormatHex(Model.R, Model.G, Model.B, HasAlpha ? Model.Alpha : null);
		var text = (Hex.Text ?? "").Trim().TrimStart('#');
		if (string.Equals(text, current, StringComparison.OrdinalIgnoreCase)) {
			Refresh();
			return;
		}

		if (!ColorMath.TryParseHex(text, out var color) || (color.A is not null && !HasAlpha)) {
			HexError.IsVisible = true;
			return;
		}

		if (color.A is { } alpha && ColorMath.ToByte(alpha) != ColorMath.ToByte(Model.Alpha)) Model.SetAlpha(alpha);
		Model.SetRgb(color.R, color.G, color.B);
	}

	/**
	 * @brief Copies "#RRGGBB" and shows a check mark for a moment
	 * @param sender  Copy button
	 * @param e       Unused
	 */
	private async void OnCopyHex(object? sender, RoutedEventArgs e) {
		if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
		await clipboard.SetTextAsync("#" + ColorMath.FormatHex(Model.R, Model.G, Model.B, HasAlpha ? Model.Alpha : null));
		CopyIcon.Kind = LucideIconKind.Check;
		DispatcherTimer.RunOnce(() => CopyIcon.Kind = LucideIconKind.Copy, TimeSpan.FromSeconds(1));
	}
}
