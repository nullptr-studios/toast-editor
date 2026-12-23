/**
 * @file gizmo_labels.hpp
 * @author Xein
 * @date 21 Dec 2026
 * @api EDITOR_API
 *
 * @brief The text of the numeric label shown next to the gizmo while dragging
 *
 * buildGizmoDrawList() puts one of these in an editor::GizmoLabel during a
 * move, rotate or scale drag: `1.0 m`, `-70.0°`, `+3.53x`. Values are
 * rounded half away from zero, so `-0.25` reads `-0.3`, and a value that
 * rounds to zero never shows a minus sign. NaN or infinity gives an empty
 * string, which the builder leaves out.
 *
 * Header-only, standard library only.
 *
 * @ingroup api_editor_native
 */

#pragma once

#include <cmath>
#include <format>
#include <string>

namespace toast {

/// Formatters for the gizmo's drag label
namespace gizmo_labels {

/**
 * @brief Rounds to a number of decimals, half away from zero, without a negative zero
 * @param value     Value to round
 * @param decimals  Decimal places to keep
 * @return The rounded value; `+0` when it rounds to zero
 */
[[nodiscard]]
inline auto roundTo(float value, int decimals) -> double {
	const double factor = std::pow(10.0, decimals);
	const double rounded = std::round(static_cast<double>(value) * factor) / factor;
	return rounded == 0.0 ? 0.0 : rounded;
}

/**
 * @brief Formats a move distance
 * @param meters  Distance moved, in meters
 * @return One decimal and ` m`, signed only when negative: `1.0 m`, `-0.3 m`; empty when not finite
 */
[[nodiscard]]
inline auto translate(float meters) -> std::string {
	if (!std::isfinite(meters)) {
		return {};
	}
	return std::format("{:.1f} m", roundTo(meters, 1));
}

/**
 * @brief Formats a rotation
 * @param degrees  Angle turned, in degrees
 * @return One decimal and a degree sign, signed only when negative: `-70.0°`; empty when not finite
 */
[[nodiscard]]
inline auto rotate(float degrees) -> std::string {
	if (!std::isfinite(degrees)) {
		return {};
	}
	return std::format("{:.1f}\xC2\xB0", roundTo(degrees, 1));
}

/**
 * @brief Formats a scale factor as the change it makes
 * @param factor  Scale factor, 1 being no change
 * @return `factor - 1` with two decimals, always signed, then `x`: `+3.53x` for 4.53, `-0.50x` for 0.5; empty when not finite
 */
[[nodiscard]]
inline auto scale(float factor) -> std::string {
	if (!std::isfinite(factor)) {
		return {};
	}
	return std::format("{:+.2f}x", roundTo(factor - 1.0f, 2));
}

}

}
