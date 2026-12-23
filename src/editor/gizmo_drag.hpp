/**
 * @file gizmo_drag.hpp
 * @author Xein
 * @date 21 Dec 2026
 * @api EDITOR_API
 *
 * @brief The modifiers a gizmo drag listens to: Ctrl flips snapping, Shift slows the cursor down
 *
 * Workspace::gizmoUpdateDragPrimary() runs every drag through these, and the
 * tests call them directly:
 *
 * | Held | Effect |
 * |---|---|
 * | Ctrl | Snapping for this drag is the opposite of the toolbar toggle (effectiveSnapping()) |
 * | Shift | The cursor moves at `gizmo.precision_factor` speed (PrecisionCursor) |
 *
 * A scale drag on an axis also measures on screen (scaleAxisFactor()), so an
 * axis pointing almost straight at the camera can't blow the scale up.
 *
 * @ingroup api_editor_native
 */

#pragma once

#include "gizmo_pick.hpp"

#include <algorithm>
#include <cmath>
#include <glm/glm.hpp>
#include <optional>

namespace toast {

/// Pure helpers for the gizmo drag modifiers and the screen-space scale measurement
namespace gizmo_drag {

/// Shortest an axis can look on screen when a scale drag measures along it, in pixels
constexpr float k_min_scale_axis_px = 8.0f;

/**
 * @brief Returns whether snapping is in effect for a drag
 * @param enabled  The toolbar toggle for the current tool
 * @param ctrl     Ctrl is held
 * @return `enabled`, flipped while Ctrl is held
 */
[[nodiscard]]
constexpr auto effectiveSnapping(bool enabled, bool ctrl) noexcept -> bool {
	return enabled != ctrl;
}

/**
 * @brief Rounds a value to the nearest snap step
 * @param value     Unsnapped value
 * @param step      Snap step; one at or below 0.0001 never snaps
 * @param snapping  Snapping is in effect, from effectiveSnapping()
 * @return @p value rounded to a multiple of @p step, or @p value unchanged
 */
[[nodiscard]]
inline auto snapped(float value, float step, bool snapping) -> float {
	if (not snapping || step <= 0.0001f) {
		return value;
	}
	return std::round(value / step) * step;
}

/**
 * @brief The cursor a drag follows, slowed down while Shift is held
 *
 * Holds the cursor position at the moment precision last turned on or off,
 * and moves away from it at full speed or at the precision factor. Turning
 * precision on or off re-anchors at the current position, so the node never
 * jumps when Shift goes down or up mid-drag.
 *
 * @code
 * PrecisionCursor cursor;
 * cursor.begin(mouse);                         // on press
 * cursor.setPrecise(shift, factor);            // when Shift changes
 * glm::vec2 at = cursor.update(mouse, shift, factor);    // each move
 * @endcode
 */
class PrecisionCursor {
public:
	/**
	 * @brief Starts a drag at the real cursor, at full speed
	 * @param raw  Cursor in viewport pixels
	 */
	void begin(glm::vec2 raw) noexcept {
		m_anchor_raw = raw;
		m_anchor_effective = raw;
		m_last_raw = raw;
		m_precise = false;
		m_factor = 1.0f;
	}

	/**
	 * @brief Turns precision on or off, re-anchoring at the current position
	 * @param precise  Shift is held
	 * @param factor   Speed while precise, `gizmo.precision_factor`
	 */
	void setPrecise(bool precise, float factor) noexcept {
		if (precise == m_precise && factor == m_factor) {
			return;
		}
		m_anchor_effective = current();
		m_anchor_raw = m_last_raw;
		m_precise = precise;
		m_factor = factor;
	}

	/**
	 * @brief Moves the real cursor and returns the one the drag follows
	 * @param raw      Cursor in viewport pixels
	 * @param precise  Shift is held; a change re-anchors first, as setPrecise() does
	 * @param factor   Speed while precise
	 * @return The cursor to drag with, in viewport pixels
	 */
	auto update(glm::vec2 raw, bool precise, float factor) noexcept -> glm::vec2 {
		setPrecise(precise, factor);
		m_last_raw = raw;
		return current();
	}

	/**
	 * @brief Returns the cursor the drag follows now
	 * @return Viewport pixels
	 */
	[[nodiscard]]
	auto current() const noexcept -> glm::vec2 {
		const float speed = m_precise ? m_factor : 1.0f;
		return m_anchor_effective + ((m_last_raw - m_anchor_raw) * speed);
	}

private:
	glm::vec2 m_anchor_raw {0.0f};          ///< Real cursor when precision last changed
	glm::vec2 m_anchor_effective {0.0f};    ///< Followed cursor when precision last changed
	glm::vec2 m_last_raw {0.0f};            ///< Latest real cursor
	bool m_precise = false;                 ///< Shift held
	float m_factor = 1.0f;                  ///< Speed while precise
};

/**
 * @brief Measures a scale drag along an axis on screen
 * @param mouse_delta_px  Cursor movement since the drag began, in pixels
 * @param axis_dir_px     The axis as drawn on screen, from the origin to one gizmo unit along it, in pixels
 * @return `dot(mouse_delta_px, axis_dir_px) / max(len(axis_dir_px), 8)`: the pixels moved along the axis,
 *         shrinking as the axis turns to face the camera instead of growing without bound
 */
[[nodiscard]]
inline auto scaleAxisPixels(glm::vec2 mouse_delta_px, glm::vec2 axis_dir_px) -> float {
	return glm::dot(mouse_delta_px, axis_dir_px) / std::max(glm::length(axis_dir_px), k_min_scale_axis_px);
}

/**
 * @brief Returns the unsnapped factor a scale drag along an axis has reached
 *
 * One gizmo unit of cursor travel along the axis, as it would look seen
 * side-on, adds 1 to the factor.
 *
 * @param projection      The camera, from gizmoProjection()
 * @param origin          Gizmo origin when the drag began
 * @param axis            Axis being scaled, unit length
 * @param scale           Gizmo scale (Workspace::gizmoScale()), the world size of one gizmo unit
 * @param mouse_delta_px  Cursor movement since the drag began, in pixels
 * @return `1 + pixels along the axis / pixels per gizmo unit`; empty when the origin is off screen
 */
[[nodiscard]]
inline auto scaleAxisFactor(
    const GizmoProjection& projection, const glm::vec3& origin, const glm::vec3& axis, float scale, glm::vec2 mouse_delta_px
) -> std::optional<float> {
	const std::optional<glm::vec2> from = projection.toPixels(origin);
	const std::optional<glm::vec2> to = projection.toPixels(origin + (axis * scale));
	if (not from.has_value() || not to.has_value() || projection.world_per_px <= 0.0f) {
		return std::nullopt;
	}
	const float unit_px = std::max(scale / projection.world_per_px, 1.0f);
	return 1.0f + (scaleAxisPixels(mouse_delta_px, *to - *from) / unit_px);
}

}
}
