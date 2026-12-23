// clang-format off
/**
 * @file gizmo_nudge.hpp
 * @author Xein
 * @date 21 Dec 2026
 * @api EDITOR_API
 *
 * @brief The math behind nudging the selection with the arrow keys
 *
 * Workspace::gizmoNudge() turns one key press into one snap step along the
 * last handle you grabbed. These helpers decide which way and how far, and
 * the tests call them directly:
 *
 * | Last handle | Left / Right | Up / Down |
 * |---|---|---|
 * | Axis or ring | Step -/+ on that axis | Nothing |
 * | Plane square | Step along the plane's first axis | Step along its second axis |
 * | Center | Move: camera right. Rotate: clockwise on screen around the screen-space ring. Scale: uniform | Move: camera up, else nothing |
 *
 * A nudge uses the snap step even with snapping off.
 *
 * @ingroup api_editor_native
 */
// clang-format on

#pragma once

#include "gizmo_layout.hpp"

#include <algorithm>
#include <array>
#include <glm/glm.hpp>
#include <glm/gtc/quaternion.hpp>
#include <optional>

namespace toast {

/// Pure helpers for arrow-key nudging
namespace gizmo_nudge {

/// Subject of the history step one nudge records
constexpr const char* k_history_subject = "Nudged";

/// Smallest scale factor a nudge can reach, same as a drag
constexpr float k_min_scale_factor = 0.01f;

/**
 * @brief Returns the step one key press takes
 * @param snap_value  The tool's snap step, whether or not snapping is on
 * @param fallback    Used when the step is too small to move anything
 * @return @p snap_value, or @p fallback at or below 0.0001
 */
[[nodiscard]]
constexpr auto stepSize(float snap_value, float fallback) noexcept -> float {
	return snap_value > 0.0001f ? snap_value : fallback;
}

/**
 * @brief Returns the two axes a plane square spans, in the order Left / Right and Up / Down use them
 * @param handle  A plane handle
 * @return Axis indices (0 X, 1 Y, 2 Z), first then second; empty for any other handle
 */
[[nodiscard]]
constexpr auto planeAxes(GizmoHandle handle) noexcept -> std::optional<std::array<int, 2>> {
	switch (handle) {
		case GizmoHandle::plane_xy: return std::array<int, 2> {0, 1};
		case GizmoHandle::plane_yz: return std::array<int, 2> {1, 2};
		case GizmoHandle::plane_xz: return std::array<int, 2> {0, 2};
		default: return std::nullopt;
	}
}

/**
 * @brief Returns the world-space offset a move nudge makes
 * @param handle       Last handle grabbed
 * @param orientation  Gizmo axes, from Workspace::gizmoOrientation()
 * @param camera_right Camera right, unit length
 * @param camera_up    Camera up, unit length
 * @param dx           Right minus left key presses
 * @param dy           Up minus down key presses
 * @param step         Meters per press
 * @return The offset; zero when the handle takes no move nudge, or the key does nothing for it
 */
[[nodiscard]]
inline auto translation(
    GizmoHandle handle, const glm::quat& orientation, const glm::vec3& camera_right, const glm::vec3& camera_up, int dx, int dy,
    float step
) noexcept -> glm::vec3 {
	const auto fx = static_cast<float>(dx) * step;
	const auto fy = static_cast<float>(dy) * step;
	switch (handle) {
		case GizmoHandle::axis_x: return (orientation * glm::vec3(1.0f, 0.0f, 0.0f)) * fx;
		case GizmoHandle::axis_y: return (orientation * glm::vec3(0.0f, 1.0f, 0.0f)) * fx;
		case GizmoHandle::axis_z: return (orientation * glm::vec3(0.0f, 0.0f, 1.0f)) * fx;
		case GizmoHandle::plane_xy:
		case GizmoHandle::plane_yz:
		case GizmoHandle::plane_xz: {
			const auto axes = *planeAxes(handle);
			glm::vec3 first {0.0f};
			glm::vec3 second {0.0f};
			first[axes[0]] = 1.0f;
			second[axes[1]] = 1.0f;
			return ((orientation * first) * fx) + ((orientation * second) * fy);
		}
		case GizmoHandle::center: return (camera_right * fx) + (camera_up * fy);
		default: return glm::vec3(0.0f);
	}
}

/**
 * @brief Returns the angle a rotate nudge turns by
 *
 * An axis ring turns counter-clockwise around its axis for Right. The center
 * (screen-space) ring turns around the axis pointing at the camera, and there
 * the sign is flipped so Right turns clockwise as you see it.
 *
 * @param handle  Last handle grabbed
 * @param dx      Right minus left key presses
 * @param step    Degrees per press
 * @return Degrees, signed, about the handle's axis (for the center, the axis
 *         towards the camera); 0 for a plane square, which has no ring
 */
[[nodiscard]]
constexpr auto rotationDegrees(GizmoHandle handle, int dx, float step) noexcept -> float {
	switch (handle) {
		case GizmoHandle::axis_x:
		case GizmoHandle::axis_y:
		case GizmoHandle::axis_z: return static_cast<float>(dx) * step;
		case GizmoHandle::center: return -static_cast<float>(dx) * step;
		default: return 0.0f;
	}
}

/**
 * @brief Returns the factor a scale nudge multiplies by
 * @param dx    Right minus left key presses
 * @param step  Scale snap step; one press adds this to the factor
 * @return `1 + dx * step`, never below `k_min_scale_factor`
 */
[[nodiscard]]
constexpr auto scaleFactor(int dx, float step) noexcept -> float {
	return std::max(1.0f + (static_cast<float>(dx) * step), k_min_scale_factor);
}

}

}
