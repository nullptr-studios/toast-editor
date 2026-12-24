/**
 * @file PickedColor.cs
 * @author Xein
 * @date 24 Dec 2026
 * @brief The color being edited in the color picker
 * @ingroup editor_components
 */

using System;

namespace editor.Components.Elements;

public sealed class PickedColor {
	private const double GreySaturation = 1e-5;

	private double m_wantedA;
	private double m_wantedB;

	public event Action? Changed;

	public double R { get; private set; } = 1;
	public double G { get; private set; } = 1;
	public double B { get; private set; } = 1;

	public double H { get; private set; }
	public double S { get; private set; }
	public double V { get; private set; } = 1;

	public double L { get; private set; } = 100;
	public double LabA { get; private set; }
	public double LabB { get; private set; }

	public double Alpha { get; private set; } = 1;
	public double Intensity { get; private set; } = 1;

	/**
	 * @brief Splits HDR into a base color and an intensity
	 * @param r      Red
	 * @param g      Green
	 * @param b      Blue
	 * @param alpha  Alpha
	 */
	public void Load(double r, double g, double b, double alpha) {
		(r, g, b) = (Positive(r), Positive(g), Positive(b));
		Intensity = Math.Max(1, Math.Max(r, Math.Max(g, b)));
		Alpha = double.IsFinite(alpha) ? Math.Clamp(alpha, 0, 1) : 1;
		ApplyRgb(r / Intensity, g / Intensity, b / Intensity);
		Changed?.Invoke();

		static double Positive(double v) => double.IsFinite(v) ? Math.Max(0, v) : 0;
	}

	/**
	 * @brief Sets the base color
	 * @param r  Red in 0..1
	 * @param g  Green
	 * @param b  Blue
	 */
	public void SetRgb(double r, double g, double b) {
		if (!Finite(r, g, b)) return;
		ApplyRgb(Math.Clamp(r, 0, 1), Math.Clamp(g, 0, 1), Math.Clamp(b, 0, 1));
		Changed?.Invoke();
	}

	/**
	 * @brief Sets the base color from HSV
	 * @param h  Hue in degrees, wraps
	 * @param s  Saturation in 0..1
	 * @param v  Value in 0..1
	 */
	public void SetHsv(double h, double s, double v) {
		if (!Finite(h, s, v)) return;
		(H, S, V) = (ColorMath.WrapHue(h), Math.Clamp(s, 0, 1), Math.Clamp(v, 0, 1));
		(R, G, B) = ColorMath.HsvToRgb(H, S, V);
		UpdateLab();
		Changed?.Invoke();
	}

	/**
	 * @brief Sets the base color from L*a*b*
	 * @param l  Lightness in 0..100
	 * @param a  Green to red
	 * @param b  Blue to yellow
	 */
	public void SetLab(double l, double a, double b) {
		if (!Finite(l, a, b)) return;
		ApplyLab(Math.Clamp(l, 0, 100), a, b);
		(m_wantedA, m_wantedB) = (LabA, LabB);
		Changed?.Invoke();
	}

	/**
	 * @brief Changes only L, going back to the picked a and b as soon as they fit again
	 * @param l  Lightness in 0..100
	 */
	public void SetLightness(double l) {
		if (!double.IsFinite(l)) return;
		ApplyLab(Math.Clamp(l, 0, 100), m_wantedA, m_wantedB);
		Changed?.Invoke();
	}

	/**
	 * @brief The base color SetLightness() would give, without changing anything
	 * @param l  Lightness in 0..100
	 * @return sRGB-encoded RGB
	 */
	public (double R, double G, double B) AtLightness(double l) {
		var (a, b) = ColorMath.FitChroma(l, m_wantedA, m_wantedB);
		return ColorMath.LabToRgb(l, a, b);
	}

	/**
	 * @param alpha  Alpha in 0..1
	 */
	public void SetAlpha(double alpha) {
		if (!double.IsFinite(alpha)) return;
		Alpha = Math.Clamp(alpha, 0, 1);
		Changed?.Invoke();
	}

	/**
	 * @param intensity  HDR multiplier, at least 1
	 */
	public void SetIntensity(double intensity) {
		if (!double.IsFinite(intensity)) return;
		Intensity = Math.Max(1, intensity);
		Changed?.Invoke();
	}

	private static bool Finite(double x, double y, double z) =>
		double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);

	private void ApplyRgb(double r, double g, double b) {
		(R, G, B) = (r, g, b);
		UpdateHsv();
		UpdateLab();
	}

	private void ApplyLab(double l, double a, double b) {
		(LabA, LabB) = ColorMath.FitChroma(l, a, b);
		L = l;
		(R, G, B) = ColorMath.LabToRgb(L, LabA, LabB);
		UpdateHsv();
	}

	private void UpdateHsv() {
		var (h, s, v) = ColorMath.RgbToHsv(R, G, B);
		V = v;
		if (v <= 0) return;
		S = s;
		if (s > GreySaturation) H = h;
	}

	private void UpdateLab() {
		(L, LabA, LabB) = ColorMath.RgbToLab(R, G, B);
		(m_wantedA, m_wantedB) = (LabA, LabB);
	}
}
