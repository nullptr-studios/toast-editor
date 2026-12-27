/**
 * @file ColorMath.cs
 * @author Xein
 * @date 24 Dec 2026
 * @brief Color conversions behind the picker
 * @ingroup editor_components
 */

using System;
using System.Globalization;

namespace editor.Components.Elements;

public static class ColorMath {
	private const double LabEpsilon = 216.0 / 24389.0;
	private const double LabKappa = 24389.0 / 27.0;

	// rounding slack so white and the primaries count as inside the gamut
	private const double GamutSlack = 1e-6;

	private const double M00 = 0.4124564, M01 = 0.3575761, M02 = 0.1804375;
	private const double M10 = 0.2126729, M11 = 0.7151522, M12 = 0.0721750;
	private const double M20 = 0.0193339, M21 = 0.1191920, M22 = 0.9503041;

	// white is the sum of each row, so grey lands on a = b = 0 exactly
	private const double WhiteX = M00 + M01 + M02;
	private const double WhiteY = M10 + M11 + M12;
	private const double WhiteZ = M20 + M21 + M22;

	private const double Det =
		M00 * (M11 * M22 - M12 * M21) - M01 * (M10 * M22 - M12 * M20) + M02 * (M10 * M21 - M11 * M20);

	/**
	 * @param value  sRGB-encoded channel
	 * @return Linear channel
	 */
	public static double ToLinear(double value) =>
		value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);

	/**
	 * @param value  Linear channel
	 * @return sRGB-encoded channel
	 */
	public static double ToEncoded(double value) =>
		value <= 0.0031308 ? value * 12.92 : 1.055 * Math.Pow(value, 1 / 2.4) - 0.055;

	/**
	 * @brief RGB to HSV; grey gives hue 0 and black gives saturation 0
	 * @param r  Red
	 * @param g  Green
	 * @param b  Blue
	 * @return Hue in 0..360, saturation and value in 0..1
	 */
	public static (double H, double S, double V) RgbToHsv(double r, double g, double b) {
		var max = Math.Max(r, Math.Max(g, b));
		var delta = max - Math.Min(r, Math.Min(g, b));
		if (max <= 0) return (0, 0, 0);
		if (delta <= 0) return (0, 0, max);

		double sector;
		if (max == r) sector = (g - b) / delta;
		else if (max == g) sector = 2 + (b - r) / delta;
		else sector = 4 + (r - g) / delta;
		return (WrapHue(sector * 60), delta / max, max);
	}

	/**
	 * @param h  Hue in degrees, any range
	 * @param s  Saturation in 0..1
	 * @param v  Value
	 * @return RGB
	 */
	public static (double R, double G, double B) HsvToRgb(double h, double s, double v) {
		var sector = WrapHue(h) / 60;
		return (Channel(5), Channel(3), Channel(1));

		double Channel(int n) {
			var k = (n + sector) % 6;
			return v - v * s * Math.Clamp(Math.Min(k, 4 - k), 0, 1);
		}
	}

	/**
	 * @param h  Hue in degrees
	 * @return The same hue in 0..360, 360 excluded
	 */
	public static double WrapHue(double h) {
		h %= 360;
		if (h < 0) h += 360;
		return h >= 360 ? 0 : h;
	}

	/**
	 * @param r  Red, sRGB-encoded
	 * @param g  Green
	 * @param b  Blue
	 * @return L*a*b* against D65
	 */
	public static (double L, double A, double B) RgbToLab(double r, double g, double b) {
		(r, g, b) = (ToLinear(r), ToLinear(g), ToLinear(b));
		var x = Compress((M00 * r + M01 * g + M02 * b) / WhiteX);
		var y = Compress((M10 * r + M11 * g + M12 * b) / WhiteY);
		var z = Compress((M20 * r + M21 * g + M22 * b) / WhiteZ);
		return (116 * y - 16, 500 * (x - y), 200 * (y - z));

		static double Compress(double t) => t > LabEpsilon ? Math.Cbrt(t) : (LabKappa * t + 16) / 116;
	}

	/**
	 * @brief L*a*b* to linear RGB without clamping, channels outside 0..1 mean the color is out of gamut
	 * @param l  Lightness
	 * @param a  Green to red
	 * @param b  Blue to yellow
	 * @return Linear RGB
	 */
	public static (double R, double G, double B) LabToLinear(double l, double a, double b) {
		var fy = (l + 16) / 116;
		var x = WhiteX * Expand(fy + a / 500);
		var y = WhiteY * Expand(fy);
		var z = WhiteZ * Expand(fy - b / 200);
		return (
			((M11 * M22 - M12 * M21) * x + (M02 * M21 - M01 * M22) * y + (M01 * M12 - M02 * M11) * z) / Det,
			((M12 * M20 - M10 * M22) * x + (M00 * M22 - M02 * M20) * y + (M02 * M10 - M00 * M12) * z) / Det,
			((M10 * M21 - M11 * M20) * x + (M01 * M20 - M00 * M21) * y + (M00 * M11 - M01 * M10) * z) / Det);

		static double Expand(double t) {
			var cube = t * t * t;
			return cube > LabEpsilon ? cube : (116 * t - 16) / LabKappa;
		}
	}

	/**
	 * @param l  Lightness
	 * @param a  Green to red
	 * @param b  Blue to yellow
	 * @return sRGB-encoded RGB clamped to 0..1
	 */
	public static (double R, double G, double B) LabToRgb(double l, double a, double b) {
		var (r, g, blue) = LabToLinear(l, a, b);
		return (Encode(r), Encode(g), Encode(blue));

		static double Encode(double v) => ToEncoded(Math.Clamp(v, 0, 1));
	}

	/**
	 * @param l  Lightness
	 * @param a  Green to red
	 * @param b  Blue to yellow
	 * @return True if sRGB can show the color
	 */
	public static bool InGamut(double l, double a, double b) {
		var (r, g, blue) = LabToLinear(l, a, b);
		return Inside(r) && Inside(g) && Inside(blue);

		static bool Inside(double v) => v is >= -GamutSlack and <= 1 + GamutSlack;
	}

	/**
	 * @brief Pulls a and b straight toward grey until the color fits in sRGB, keeping L and the hue angle
	 * @param l  Lightness
	 * @param a  Green to red
	 * @param b  Blue to yellow
	 * @return The a and b to use; the same ones if they already fit
	 */
	public static (double A, double B) FitChroma(double l, double a, double b) {
		// black and white have no chroma, the slack would leave a speck of it
		if (l is <= 0 or >= 100) return (0, 0);
		if (InGamut(l, a, b)) return (a, b);
		double inside = 0, outside = 1;
		for (var i = 0; i < 24; i++) {
			var middle = (inside + outside) / 2;
			if (InGamut(l, a * middle, b * middle)) inside = middle;
			else outside = middle;
		}

		return (a * inside, b * inside);
	}

	/**
	 * @brief The a and b range sRGB reaches at one lightness
	 *
	 * A fixed L cuts the RGB cube with a plane. a and b only grow with X and Z, so their extremes are
	 * at the cut's corners, which lie on the cube's twelve edges.
	 * @param l  Lightness, between 0 and 100 exclusive
	 * @return Smallest and largest a and b
	 */
	public static (double MinA, double MaxA, double MinB, double MaxB) SliceBounds(double l) {
		var (y, _, _) = LabToLinear(l, 0, 0); // a grey's linear channels are its luminance
		double[] weights = [M10 / WhiteY, M11 / WhiteY, M12 / WhiteY];
		var bounds = (MinA: 0.0, MaxA: 0.0, MinB: 0.0, MaxB: 0.0);
		Span<double> rgb = stackalloc double[3];
		for (var free = 0; free < 3; free++) {
			var (first, second) = ((free + 1) % 3, (free + 2) % 3);
			for (var corner = 0; corner < 4; corner++) {
				(rgb[first], rgb[second]) = (corner & 1, corner >> 1);
				rgb[free] = (y - rgb[first] * weights[first] - rgb[second] * weights[second]) / weights[free];
				if (rgb[free] is < 0 or > 1) continue;
				var (_, a, b) = RgbToLab(ToEncoded(rgb[0]), ToEncoded(rgb[1]), ToEncoded(rgb[2]));
				bounds = (Math.Min(bounds.MinA, a), Math.Max(bounds.MaxA, a), Math.Min(bounds.MinB, b), Math.Max(bounds.MaxB, b));
			}
		}

		return bounds;
	}

	/**
	 * @brief Maps the -1..1 square onto the unit disc, corners land on the rim
	 * @param x  Square x
	 * @param y  Square y
	 * @return Point in the unit disc
	 */
	public static (double U, double V) SquareToDisc(double x, double y) =>
		(x * Math.Sqrt(1 - y * y / 2), y * Math.Sqrt(1 - x * x / 2));

	/**
	 * @brief Inverse of SquareToDisc(); points outside the disc are moved to the rim first
	 * @param u  Disc x
	 * @param v  Disc y
	 * @return Point in the -1..1 square
	 */
	public static (double X, double Y) DiscToSquare(double u, double v) {
		var length = Math.Sqrt(u * u + v * v);
		if (length > 1) (u, v) = (u / length, v / length);

		var root = 2 * Math.Sqrt(2);
		var t = u * u - v * v;
		return (
			Math.Clamp((Root(2 + t + root * u) - Root(2 + t - root * u)) / 2, -1, 1),
			Math.Clamp((Root(2 - t + root * v) - Root(2 - t - root * v)) / 2, -1, 1));

		static double Root(double value) => Math.Sqrt(Math.Max(0, value));
	}

	/**
	 * @param value  Channel in 0..1
	 * @return Rounded, clamped 0..255 byte
	 */
	public static byte ToByte(double value) => (byte)Math.Clamp(Math.Round(value * 255), 0, 255);

	/**
	 * @brief Formats a color as uppercase RRGGBB, or RRGGBBAA with @p alpha
	 * @param r      Red in 0..1
	 * @param g      Green
	 * @param b      Blue
	 * @param alpha  Alpha in 0..1, or null to leave it out
	 * @return Hex digits without the #
	 */
	public static string FormatHex(double r, double g, double b, double? alpha = null) {
		var text = $"{ToByte(r):X2}{ToByte(g):X2}{ToByte(b):X2}";
		return alpha is { } a ? text + ToByte(a).ToString("X2") : text;
	}

	/**
	 * @brief Reads RRGGBB or RRGGBBAA, with or without a leading #
	 * @param text   Typed text
	 * @param color  Channels in 0..1; A is null when the text has no alpha digits
	 * @return False if it isn't a hex color
	 */
	public static bool TryParseHex(string? text, out (double R, double G, double B, double? A) color) {
		color = default;
		var digits = (text ?? "").Trim().TrimStart('#');
		if (digits.Length is not (6 or 8)) return false;
		if (!uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)) return false;

		double? alpha = null;
		if (digits.Length == 8) {
			alpha = (value & 0xff) / 255.0;
			value >>= 8;
		}

		color = (((value >> 16) & 0xff) / 255.0, ((value >> 8) & 0xff) / 255.0, (value & 0xff) / 255.0, alpha);
		return true;
	}
}
