/**
 * @file gizmo_layout.hpp
 * @author Xein
 * @date 08 Dec 2026
 * @api EDITOR_API
 *
 * @brief Gizmo tool and handle ids plus the shared geometry the gizmo is drawn and picked with
 *
 * Lengths are in "gizmo units" unless their name ends in `_px`.
 * Workspace::gizmoScale() makes one gizmo unit `gizmo.size_px` pixels on
 * screen (100 by default), so the gizmo keeps the same size however far
 * away the node is. `_px` sizes are screen pixels: the center ring, the
 * labels and every hit area, which is why a thin gizmo stays easy to grab.
 * Line widths come from `gizmo.line_width_px` through
 * GizmoRenderState::line_width_px; the `_width_px` constants here are its
 * default.
 * Drawing (gizmo_draw.cpp) and hit-testing (gizmo_pick.cpp) both read these,
 * which is what keeps the clickable area lined up with what you see.
 *
 * Public so editor::GizmoDrawList builders and renderer gizmo passes can
 * read the same numbers. It needs glm alone.
 *
 * @ingroup api_editor_native
 */

#pragma once

#include <cmath>
#include <cstdint>
#include <glm/glm.hpp>
#include <utility>

namespace toast {

/**
 * @brief The viewport toolbar's tools, the values travel as integers in `SetGizmoTool`
 * @ingroup api_editor_native
 */
enum class GizmoTool : uint8_t {
	select,          ///< Click to select; no gizmo
	translate,       ///< Move arrows, plane squares and the center box
	rotate,          ///< Three rings
	scale,           ///< Axis lines with cubes and the center box for uniform scale
	ruler,           ///< Click points to measure; see Ruler
	volume_faces,    ///< Move gizmo placed at the node's handle pivot instead of its origin
};

/**
 * @brief A grabbable part of the gizmo
 *
 * 0 to 6 are the transform gizmo. 7 to 12 are size handles: the dots a node
 * type exposes through `toast::gizmo::INodeHandles` (collider extents, light
 * radius and so on), two per axis, negative side first.
 *
 * @ingroup api_editor_native
 */
enum class GizmoHandle : int8_t {
	none = -1,          ///< Nothing under the cursor
	axis_x = 0,         ///< X arrow, line or ring
	axis_y = 1,         ///< Y arrow, line or ring
	axis_z = 2,         ///< Z arrow, line or ring
	plane_xy = 3,       ///< Move on the XY plane
	plane_yz = 4,       ///< Move on the YZ plane
	plane_xz = 5,       ///< Move on the XZ plane
	center = 6,         ///< Free move on the camera plane, or uniform scale

	size_neg_x = 7,     ///< Size handle, -X side
	size_pos_x = 8,     ///< Size handle, +X side
	size_neg_y = 9,     ///< Size handle, -Y side
	size_pos_y = 10,    ///< Size handle, +Y side
	size_neg_z = 11,    ///< Size handle, -Z side
	size_pos_z = 12,    ///< Size handle, +Z side
};

/// Gizmo dimensions and handle helpers shared by drawing and picking
namespace gizmo_layout {

/**
 * @brief Tells size handles from transform handles
 * @param handle  Handle
 * @return True for `size_neg_x` through `size_pos_z`
 */
[[nodiscard]]
constexpr auto isSizeHandle(GizmoHandle handle) noexcept -> bool {
	return handle >= GizmoHandle::size_neg_x && handle <= GizmoHandle::size_pos_z;
}

/**
 * @brief Returns the local axis a size handle moves along
 * @param handle  A size handle
 * @return 0 for X, 1 for Y, 2 for Z
 */
[[nodiscard]]
constexpr auto sizeHandleAxis(GizmoHandle handle) noexcept -> int {
	return (static_cast<int>(handle) - static_cast<int>(GizmoHandle::size_neg_x)) / 2;
}

/**
 * @brief Returns which side of the node a size handle is on
 * @param handle  A size handle
 * @return -1 for the negative side, 1 for the positive one
 */
[[nodiscard]]
constexpr auto sizeHandleSign(GizmoHandle handle) noexcept -> float {
	return (static_cast<int>(handle) - static_cast<int>(GizmoHandle::size_neg_x)) % 2 == 0 ? -1.0f : 1.0f;
}

/// Gizmo size as a fraction of the camera distance (or of the ortho height), used only while the viewport size is unknown
/// and Workspace::gizmoScale() can't turn `gizmo.size_px` into meters; one gizmo unit at 1 m away is then 0.15 m
constexpr float k_screen_size = 0.15f;

constexpr float k_shaft_length = 0.8f;    ///< Length of a move arrow's shaft and of a scale line
constexpr float k_shaft_half_size =
    0.02f;    ///< Half thickness of a shaft, unused here; mafia-voxels keeps a copy in render_frame.hpp
constexpr float k_head_length = 0.25f;       ///< Length of a move arrow's head
constexpr float k_head_half_size = 0.06f;    ///< Half width of an arrow head; unused here, same as above
constexpr float k_head_radius = 0.07f;       ///< Base radius of the cone that tips a move arrow
constexpr int k_head_sides = 12;             ///< Sides of an arrowhead cone

/// Distance from the origin to a plane square's near corner, along both of its axes; the square spans `k_plane_offset` to
/// `k_plane_offset + k_plane_size`, centered about 60% of the way along an arrow
constexpr float k_plane_offset = 0.55f;
constexpr float k_plane_size = 0.16f;    ///< Side length of a plane square

constexpr float k_ring_radius = 0.9f;    ///< Rotate ring radius
constexpr int k_ring_segments = 48;      ///< Line segments per drawn ring
constexpr float k_ring_back_darken =
    0.4f;    ///< How much darker the far half of a rotate ring draws: its color times `1 - k_ring_back_darken`
constexpr float k_screen_ring_scale = 1.2f;        ///< Radius of the white screen-space rotate ring, in rotate ring radii

constexpr float k_scale_head_half_size = 0.07f;    ///< Half size of the cube at the end of a scale line
constexpr float k_scale_ball_radius = 0.08f;       ///< Radius of the ball at the center of the scale gizmo

constexpr float k_shaft_width_px = 2.0f;           ///< Default width of shafts and scale lines, in pixels (`gizmo.line_width_px`)
constexpr float k_ring_width_px = 2.0f;            ///< Default width of rings, in pixels (`gizmo.line_width_px`)
constexpr float k_shaft_hit_px = 12.0f;    ///< Width of the band around a shaft that grabs it, in pixels, centered on the line
constexpr float k_ring_hit_px = 12.0f;     ///< Width of the band around a ring that grabs it, in pixels, centered on the line

constexpr float k_center_ring_radius_px = 10.0f;    ///< Radius of the move gizmo's screen-facing center ring, in pixels
constexpr float k_center_dot_radius_px = 3.0f;      ///< Radius of the dot inside the center ring, in pixels
constexpr float k_center_hit_px =
    18.0f;    ///< Grab radius of the center handle around the projected origin, in pixels; wins over everything else

constexpr float k_snap_tick_length_px =
    4.0f;     ///< Length of the four tick marks outside the move center ring while snapping is on, in pixels

constexpr float k_delta_dot_radius_px = 3.0f;    ///< Radius of the dot at a drag's start, in pixels (a 6 px dot)
constexpr float k_wedge_alpha = 0.35f;           ///< Opacity of the wedge a rotate drag fills over the angle swept
constexpr int k_wedge_min_segments = 32;         ///< Fewest triangles in a rotate wedge, however small the angle
constexpr int k_wedge_segments_per_turn = 64;    ///< Wedge triangles per full turn, once that is more than `k_wedge_min_segments`
constexpr float k_label_offset_x_px = 24.0f;     ///< Drag label's top left corner, right of the projected gizmo origin, in pixels
constexpr float k_label_offset_y_px = -24.0f;    ///< Drag label's top left corner, relative to the projected gizmo origin (+Y
                                                 ///< down, so negative is above), in pixels

constexpr float k_axis_fade_start_dot =
    0.95f;    ///< `|dot(axis, view_dir)|` at which an axis starts fading out as it turns to face the camera
constexpr float k_axis_hide_dot = 0.99f;    ///< `|dot(axis, view_dir)|` at and above which an axis is hidden and can't be grabbed

constexpr float k_plane_fade_start_dot =
    0.25f;    ///< `|dot(plane normal, view_dir)|` below which a plane square starts fading out as it turns edge-on
constexpr float k_plane_hide_dot =
    0.1f;     ///< `|dot(plane normal, view_dir)|` at and below which a plane square is hidden and can't be grabbed

constexpr float k_size_dot_half_size = 0.05f;     ///< Radius of a drawn size handle dot
constexpr float k_size_dot_hit_radius = 0.09f;    ///< Grab radius of a size handle dot
constexpr float k_min_collider_extent = 0.01f;    ///< Smallest extent a size drag may leave, unused here

/**
 * @brief Returns how visible an axis is, fading it out as it turns to point at the camera
 *
 * An axis seen end-on projects to a dot: it can't be aimed at and a drag
 * along it would blow up. Drawing multiplies the axis's alpha by this, and
 * picking skips an axis whose value is 0.
 *
 * @param axis      Axis direction, unit length
 * @param view_dir  Direction the camera looks at the gizmo along, unit length; zero counts as side-on
 * @return 1 while `|dot(axis, view_dir)|` is below `k_axis_fade_start_dot`, 0 at or above
 *         `k_axis_hide_dot`, and a linear blend in between
 */
[[nodiscard]]
inline auto axisAlpha(const glm::vec3& axis, const glm::vec3& view_dir) -> float {
	const float facing = std::abs(glm::dot(axis, view_dir));
	if (facing >= k_axis_hide_dot) {
		return 0.0f;
	}
	if (facing <= k_axis_fade_start_dot) {
		return 1.0f;
	}
	return (k_axis_hide_dot - facing) / (k_axis_hide_dot - k_axis_fade_start_dot);
}

/**
 * @brief Returns how visible a plane square is, fading it out as it turns edge-on to the camera
 *
 * A square seen edge-on collapses onto the shafts beside it and would steal
 * their clicks. Drawing multiplies its alpha by this, and picking skips a
 * square whose value is 0.
 *
 * @param normal    Plane normal, unit length
 * @param view_dir  Direction the camera looks at the gizmo along, unit length; zero counts as face-on
 * @return 1 while `|dot(normal, view_dir)|` is at or above `k_plane_fade_start_dot`, 0 at or below
 *         `k_plane_hide_dot`, and a linear blend in between
 */
[[nodiscard]]
inline auto planeAlpha(const glm::vec3& normal, const glm::vec3& view_dir) -> float {
	if (glm::dot(view_dir, view_dir) < 1e-12f) {
		return 1.0f;
	}
	const float facing = std::abs(glm::dot(normal, view_dir));
	if (facing <= k_plane_hide_dot) {
		return 0.0f;
	}
	if (facing >= k_plane_fade_start_dot) {
		return 1.0f;
	}
	return (facing - k_plane_hide_dot) / (k_plane_fade_start_dot - k_plane_hide_dot);
}

/**
 * @brief Adds one frame of a rotate drag to the angle swept so far, unwrapping across +-180 degrees
 *
 * `atan2` jumps from pi to -pi as the cursor goes round, so a rotate drag
 * can't subtract its start angle from the current one. It adds the
 * shortest step since the last frame instead, which keeps counting past a
 * full turn: three quarter turns read 270 degrees, not -90.
 *
 * @param swept     Angle swept so far, radians, not snapped
 * @param previous  Raw `atan2` angle of the cursor last frame, radians
 * @param current   Raw `atan2` angle of the cursor this frame, radians
 * @return `swept` plus the step from @p previous to @p current, wrapped to -pi..pi
 */
[[nodiscard]]
inline auto accumulateAngle(float swept, float previous, float current) -> float {
	constexpr float two_pi = 6.28318530717958647692f;
	return swept + std::remainder(current - previous, two_pi);
}

/**
 * @brief Returns two unit vectors that span the plane a rotate ring lies in
 *
 * The rotate drag measures angles in this basis, so the drawn ring and the
 * drag math have to agree on it.
 *
 * @param axis  Ring axis, unit length
 * @return `u` and `v`, perpendicular to `axis` and to each other
 */
inline auto ringBasis(const glm::vec3& axis) -> std::pair<glm::vec3, glm::vec3> {
	const glm::vec3 reference = std::abs(glm::dot(axis, glm::vec3(0, 0, 1))) > 0.99f ? glm::vec3(1, 0, 0) : glm::vec3(0, 0, 1);
	const glm::vec3 u = glm::normalize(glm::cross(axis, reference));
	const glm::vec3 v = glm::cross(axis, u);
	return {u, v};
}

}
}
