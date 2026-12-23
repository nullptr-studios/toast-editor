/**
 * @file gizmo_draw.cpp
 *
 * buildGizmoDrawList() turns a GizmoRenderState into world-space lines and
 * triangles. Workspace::drawGizmo() hands the result to a renderer with a
 * gizmo pass, or draws it through `toast::debug` lines (gizmo_fallback.cpp)
 * with depth testing off, so the gizmo shows through geometry either way.
 *
 * @ingroup api_editor_native
 */

#include "gizmo_builder.hpp"
#include "gizmo_labels.hpp"
#include "viewport.hpp"
#include "workspace.hpp"

#include <algorithm>
#include <cmath>
#include <glm/gtc/constants.hpp>
#include <string>
#include <toast/debug/draw.hpp>
#include <toast/services.hpp>
#include <utility>

namespace toast {

namespace _detail {

/// X, Y and Z handle colors
constexpr glm::vec4 k_axis_colors[3] = {gizmo_palette::k_red, gizmo_palette::k_green, gizmo_palette::k_blue};

/// Segments per circle of a size dot
constexpr int k_size_dot_segments = 24;
/// Segments of the center ring and the filled dot inside it
constexpr int k_center_ring_segments = 24;
/// Pixels per gizmo unit assumed when GizmoRenderState::world_per_px is 0
constexpr float k_fallback_px_per_unit = 100.0f;
/// Latitude bands of the scale gizmo's center ball
constexpr int k_ball_stacks = 6;
/// Longitude slices of the scale gizmo's center ball
constexpr int k_ball_slices = 10;

/**
 * @brief Multiplies a color's alpha
 * @param color  Color
 * @param alpha  Factor, 0 to 1
 * @return The color with `a * alpha`
 */
static auto withAlpha(glm::vec4 color, float alpha) -> glm::vec4 {
	color.a *= alpha;
	return color;
}

/**
 * @brief Darkens a color, keeping its alpha
 * @param color   Color
 * @param amount  0 leaves it, 1 makes it black
 * @return The darker color
 */
static auto darker(glm::vec4 color, float amount) -> glm::vec4 {
	return {glm::vec3(color) * (1.0f - amount), color.a};
}

/**
 * @brief Picks a handle's color: dragged or hovered turn yellow
 * @param handle  Handle being drawn
 * @param state   Current gizmo state
 * @param base    Its normal color
 * @return The color, hover only shows while nothing is being dragged
 */
static auto colorOf(GizmoHandle handle, const GizmoRenderState& state, glm::vec4 base) -> glm::vec4 {
	if (state.active == handle) {
		return gizmo_palette::k_yellow;
	}
	if (state.active == GizmoHandle::none && state.hover == handle) {
		return gizmo_palette::k_yellow;
	}
	return base;
}

/**
 * @brief Appends a line
 * @param out       List
 * @param a         Start
 * @param b         End
 * @param color     Color
 * @param width_px  Width on screen, in pixels
 */
static void addLine(editor::GizmoDrawList& out, const glm::vec3& a, const glm::vec3& b, const glm::vec4& color, float width_px) {
	out.lines.push_back({.a = a, .b = b, .color = color, .width_px = width_px});
}

/**
 * @brief Appends a triangle, its normal taken from the winding
 * @param out    List
 * @param a      First corner
 * @param b      Second corner
 * @param c      Third corner, counter-clockwise seen from the front
 * @param color  Color
 */
static void
    addTriangle(editor::GizmoDrawList& out, const glm::vec3& a, const glm::vec3& b, const glm::vec3& c, const glm::vec4& color) {
	const glm::vec3 cross = glm::cross(b - a, c - a);
	const float length = glm::length(cross);
	const glm::vec3 normal = length > 0.0f ? cross / length : glm::vec3(0.0f);
	out.triangles.push_back({.a = a, .b = b, .c = c, .normal = normal, .color = color});
}

/**
 * @brief Appends a filled square as two triangles
 * @param out     List
 * @param center  Center
 * @param u       Half edge along one side
 * @param v       Half edge along the other; `u x v` is the front
 * @param color   Color
 */
static void
    addQuad(editor::GizmoDrawList& out, const glm::vec3& center, const glm::vec3& u, const glm::vec3& v, const glm::vec4& color) {
	const glm::vec3 a = center - u - v;
	const glm::vec3 b = center + u - v;
	const glm::vec3 c = center + u + v;
	const glm::vec3 d = center - u + v;
	addTriangle(out, a, b, c, color);
	addTriangle(out, a, c, d, color);
}

/**
 * @brief Appends a solid cube, oriented with the gizmo axes, as twelve triangles
 * @param out     List
 * @param center  Center
 * @param axes    Gizmo X, Y and Z, unit length and right-handed
 * @param half    Half edge length
 * @param color   Color
 */
static void
    addCube(editor::GizmoDrawList& out, const glm::vec3& center, const glm::vec3 (&axes)[3], float half, const glm::vec4& color) {
	for (int i = 0; i < 3; ++i) {
		const glm::vec3 n = axes[i] * half;
		const glm::vec3 u = axes[(i + 1) % 3] * half;
		const glm::vec3 v = axes[(i + 2) % 3] * half;
		addQuad(out, center + n, u, v, color);    // u x v = +n
		addQuad(out, center - n, v, u, color);    // v x u = -n
	}
}

/**
 * @brief Appends a solid cone arrowhead, tip at @p tip, closed at its base
 * @param out        List
 * @param tip        Point of the head
 * @param direction  Unit direction the arrow points in
 * @param length     Head length
 * @param radius     Base radius
 * @param color      Color
 */
static void addArrowHead(
    editor::GizmoDrawList& out, const glm::vec3& tip, const glm::vec3& direction, float length, float radius,
    const glm::vec4& color
) {
	constexpr int sides = gizmo_layout::k_head_sides;
	const auto [u, v] = gizmo_layout::ringBasis(direction);
	const glm::vec3 base = tip - direction * length;
	glm::vec3 corners[sides];
	for (int s = 0; s < sides; ++s) {
		const float angle = glm::two_pi<float>() * static_cast<float>(s) / static_cast<float>(sides);
		corners[s] = base + (u * std::cos(angle) + v * std::sin(angle)) * radius;
	}
	for (int s = 0; s < sides; ++s) {
		addTriangle(out, corners[s], corners[(s + 1) % sides], tip, color);
	}
	// base cap, facing back along the shaft
	for (int s = 1; s + 1 < sides; ++s) {
		addTriangle(out, corners[0], corners[s + 1], corners[s], color);
	}
}

/**
 * @brief Appends a solid ball, poles along @p w
 * @param out     List
 * @param center  Center
 * @param axes    Gizmo X, Y and Z, unit length and right-handed
 * @param radius  Radius
 * @param color   Color
 */
static void addBall(
    editor::GizmoDrawList& out, const glm::vec3& center, const glm::vec3 (&axes)[3], float radius, const glm::vec4& color
) {
	const auto point = [&](int stack, int slice) {
		const float theta = glm::pi<float>() * static_cast<float>(stack) / static_cast<float>(k_ball_stacks);
		const float phi = glm::two_pi<float>() * static_cast<float>(slice) / static_cast<float>(k_ball_slices);
		return center +
		       (((axes[0] * std::cos(phi)) + (axes[1] * std::sin(phi))) * std::sin(theta) + (axes[2] * std::cos(theta))) * radius;
	};
	// latitude down from the +Z pole, longitude counter-clockwise around Z:
	// the winding below faces outwards, and the pole bands drop the triangle
	// that would collapse into the pole
	for (int i = 0; i < k_ball_stacks; ++i) {
		for (int j = 0; j < k_ball_slices; ++j) {
			const glm::vec3 a = point(i, j);
			const glm::vec3 b = point(i + 1, j);
			const glm::vec3 c = point(i + 1, j + 1);
			const glm::vec3 d = point(i, j + 1);
			if (i + 1 < k_ball_stacks) {
				addTriangle(out, a, b, c, color);
			}
			if (i > 0) {
				addTriangle(out, a, c, d, color);
			}
		}
	}
}

/**
 * @brief Appends a filled disc as a triangle fan, front facing `u x v`
 * @param out       List
 * @param center    Center
 * @param u         Unit vector in the disc's plane
 * @param v         Second unit vector in the plane, perpendicular to @p u
 * @param radius    Radius
 * @param segments  Fan triangles
 * @param color     Color
 */
static void addDisc(
    editor::GizmoDrawList& out, const glm::vec3& center, const glm::vec3& u, const glm::vec3& v, float radius, int segments,
    const glm::vec4& color
) {
	glm::vec3 previous = center + u * radius;
	for (int s = 1; s <= segments; ++s) {
		const float angle = glm::two_pi<float>() * static_cast<float>(s) / static_cast<float>(segments);
		const glm::vec3 next = center + (u * std::cos(angle) + v * std::sin(angle)) * radius;
		addTriangle(out, center, previous, next, color);
		previous = next;
	}
}

/**
 * @brief Appends a circle as line segments
 * @param out       List
 * @param center    Center
 * @param u         Unit vector in the circle's plane
 * @param v         Second unit vector in the plane, perpendicular to @p u
 * @param radius    Radius
 * @param segments  Segment count
 * @param color     Color
 * @param width_px  Width on screen, in pixels
 */
static void addCircle(
    editor::GizmoDrawList& out, const glm::vec3& center, const glm::vec3& u, const glm::vec3& v, float radius, int segments,
    const glm::vec4& color, float width_px
) {
	glm::vec3 previous = center + u * radius;
	for (int s = 1; s <= segments; ++s) {
		const float angle = glm::two_pi<float>() * static_cast<float>(s) / static_cast<float>(segments);
		const glm::vec3 next = center + (u * std::cos(angle) + v * std::sin(angle)) * radius;
		addLine(out, previous, next, color, width_px);
		previous = next;
	}
}

/**
 * @brief Appends a rotate ring, its half away from the camera darkened by `k_ring_back_darken`
 * @param out       List
 * @param center    Gizmo origin
 * @param axis      Ring axis, unit length
 * @param radius    Radius
 * @param view_dir  Camera-to-gizmo direction; zero draws the whole ring at full color
 * @param color     Front color
 * @param width_px  Width on screen, in pixels
 */
static void addRotateRing(
    editor::GizmoDrawList& out, const glm::vec3& center, const glm::vec3& axis, float radius, const glm::vec3& view_dir,
    const glm::vec4& color, float width_px
) {
	// same basis as the rotate drag measures angles in
	const auto [u, v] = gizmo_layout::ringBasis(axis);
	const glm::vec4 back = darker(color, gizmo_layout::k_ring_back_darken);
	constexpr int segments = gizmo_layout::k_ring_segments;
	glm::vec3 previous = center + u * radius;
	for (int s = 1; s <= segments; ++s) {
		const float angle = glm::two_pi<float>() * static_cast<float>(s) / static_cast<float>(segments);
		const glm::vec3 next = center + (u * std::cos(angle) + v * std::sin(angle)) * radius;
		// a segment whose middle lies beyond the origin, seen from the camera, is the far half
		const bool far_half = glm::dot((previous + next) * 0.5f - center, view_dir) > 0.0f;
		addLine(out, previous, next, far_half ? back : color, width_px);
		previous = next;
	}
}

/**
 * @brief Appends a translucent wedge over the angle a rotate drag swept, as a triangle fan from the center
 * @param out          List
 * @param center       Gizmo origin
 * @param axis         Axis the drag turns around, unit length
 * @param radius       Wedge radius, the dragged ring's
 * @param start_angle  Where the drag began, radians in gizmo_layout::ringBasis() of @p axis
 * @param swept        Angle swept in radians, positive turns counter-clockwise around @p axis; at most one full turn
 *                     either way is drawn, so a drag that goes round several times doesn't stack translucent fans
 * @param color        Fill color, alpha already applied
 */
static void addWedge(
    editor::GizmoDrawList& out, const glm::vec3& center, const glm::vec3& axis, float radius, float start_angle, float swept,
    const glm::vec4& color
) {
	const auto [u, v] = gizmo_layout::ringBasis(axis);
	swept = std::clamp(swept, -glm::two_pi<float>(), glm::two_pi<float>());
	const float turns = std::abs(swept) / glm::two_pi<float>();
	const int segments = std::max(
	    gizmo_layout::k_wedge_min_segments,
	    static_cast<int>(std::ceil(turns * static_cast<float>(gizmo_layout::k_wedge_segments_per_turn)))
	);
	const auto rim = [&](int s) {
		const float angle = start_angle + (swept * static_cast<float>(s) / static_cast<float>(segments));
		return center + (u * std::cos(angle) + v * std::sin(angle)) * radius;
	};
	glm::vec3 previous = rim(0);
	for (int s = 1; s <= segments; ++s) {
		const glm::vec3 next = rim(s);
		addTriangle(out, center, previous, next, color);
		previous = next;
	}
}

/**
 * @brief Appends what a transform drag shows besides its handle
 *
 * A dotted white delta line from where the drag began to where it is now,
 * with a dot at its start; for rotate, the line runs from the center to the
 * start point's new place on the ring, over a wedge filling the angle swept.
 * Then the numeric label, unless `state.show_labels` is off.
 *
 * @param state         Gizmo state; `state.active` is a transform handle
 * @param axes          Gizmo X, Y and Z, unit length
 * @param world_per_px  World size of one pixel at the gizmo
 * @param out           List to append to
 */
static void
    addDragFeedback(const GizmoRenderState& state, const glm::vec3 (&axes)[3], float world_per_px, editor::GizmoDrawList& out) {
	const float scale = state.size_handle_scale;
	const glm::vec3 origin = state.origin;
	const int axis =
	    state.active >= GizmoHandle::axis_x && state.active <= GizmoHandle::axis_z ? static_cast<int>(state.active) : -1;

	glm::vec3 start = origin;
	glm::vec3 end = origin;
	std::string text;
	switch (state.tool) {
		case GizmoTool::translate: {
			// an axis drag reads signed along its axis, a plane or free drag the distance
			start = state.drag_start_origin;
			const glm::vec3 moved = origin - start;
			text = gizmo_labels::translate(axis >= 0 ? glm::dot(moved, axes[axis]) : glm::length(moved));
			break;
		}
		case GizmoTool::rotate: {
			// Blender style: a line from the center, here to where the grabbed
			// point of the ring has turned to, over the wedge it swept
			if (glm::dot(state.drag_axis, state.drag_axis) < 1e-12f) {
				break;
			}
			const bool screen_ring = state.active == GizmoHandle::center;
			const float radius = gizmo_layout::k_ring_radius * (screen_ring ? gizmo_layout::k_screen_ring_scale : 1.0f) * scale;
			const glm::vec4 base = axis >= 0 ? k_axis_colors[axis] : gizmo_palette::k_white;
			if (std::abs(state.drag_angle) > 1e-5f) {
				addWedge(
				    out,
				    origin,
				    state.drag_axis,
				    radius,
				    state.drag_start_angle,
				    state.drag_angle,
				    withAlpha(base, gizmo_layout::k_wedge_alpha)
				);
			}
			const auto [u, v] = gizmo_layout::ringBasis(state.drag_axis);
			const float now = state.drag_start_angle + state.drag_angle;
			end = origin + (u * std::cos(now) + v * std::sin(now)) * radius;
			text = gizmo_labels::rotate(glm::degrees(state.drag_angle));
			break;
		}
		case GizmoTool::scale: {
			// from where the handle sat to where it is now: the cube's
			// center for an axis, a point above the ball for uniform scale,
			// which grows as the cursor goes up the screen
			const float factor = state.drag_scale_factor;
			if (axis >= 0) {
				start = origin + axes[axis] * gizmo_layout::k_shaft_length * scale;
				end = origin + axes[axis] * gizmo_layout::k_shaft_length * factor * scale;
			} else {
				start = origin + state.camera_up * gizmo_layout::k_scale_ball_radius * scale;
				end = start + state.camera_up * (factor - 1.0f) * scale;
			}
			text = gizmo_labels::scale(factor);
			break;
		}
		default: return;
	}

	if (glm::distance(start, end) > 1e-6f) {
		out.lines.push_back({.a = start, .b = end, .color = gizmo_palette::k_white, .width_px = state.line_width_px, .dotted = true});
	}
	addDisc(
	    out,
	    start,
	    state.camera_right,
	    state.camera_up,
	    gizmo_layout::k_delta_dot_radius_px * world_per_px,
	    k_center_ring_segments,
	    gizmo_palette::k_white
	);

	if (state.show_labels && !text.empty()) {
		out.labels.push_back({
		  .anchor = origin,
		  .offset_px = {gizmo_layout::k_label_offset_x_px, gizmo_layout::k_label_offset_y_px},
		  .text = std::move(text)
		});
	}
}

}

using namespace _detail;

void buildGizmoDrawList(const GizmoRenderState& state, editor::GizmoDrawList& out) {
	// all lengths below are gizmo_layout units times the screen-constant
	// scale, or gizmo_layout pixels times world_per_px: the same numbers the
	// picking code (gizmo_pick.cpp) tests against
	const float scale = state.size_handle_scale;
	const float world_per_px = state.world_per_px > 0.0f ? state.world_per_px : scale / k_fallback_px_per_unit;
	// gizmo.line_width_px, for every line below
	const float width = state.line_width_px > 0.0f ? state.line_width_px : gizmo_layout::k_shaft_width_px;
	const glm::quat q = state.orientation;
	const glm::vec3 origin = state.origin;
	const glm::vec3 axes[3] = {q * glm::vec3(1, 0, 0), q * glm::vec3(0, 1, 0), q * glm::vec3(0, 0, 1)};

	// per-axis parts: arrows for move, lines with a cube for scale (the
	// dragged one stretches by the live scale factor), rings for rotate.
	// move and scale axes fade out as they turn to face the camera, except
	// the one being dragged, which has to stay visible
	// while a transform handle is dragged, only that handle is drawn; the
	// rest of the gizmo, and the size dots, come back when the drag ends
	const bool dragging = state.active != GizmoHandle::none && !gizmo_layout::isSizeHandle(state.active);
	const auto shows = [&](GizmoHandle handle) { return !dragging || state.active == handle; };

	if (state.visible) {
		for (int i = 0; i < 3; ++i) {
			const auto handle = static_cast<GizmoHandle>(i);
			if (!shows(handle)) {
				continue;
			}
			const glm::vec4 color = colorOf(handle, state, k_axis_colors[i]);
			switch (state.tool) {
				case GizmoTool::translate: {
					const float alpha = state.active == handle ? 1.0f : gizmo_layout::axisAlpha(axes[i], state.view_dir);
					if (alpha <= 0.0f) {
						break;
					}
					const float head = gizmo_layout::k_head_length * scale;
					const glm::vec3 tip = origin + axes[i] * (gizmo_layout::k_shaft_length + gizmo_layout::k_head_length) * scale;
					addLine(out, origin, tip - axes[i] * head, withAlpha(color, alpha), width);
					addArrowHead(out, tip, axes[i], head, gizmo_layout::k_head_radius * scale, withAlpha(color, alpha));
					break;
				}
				case GizmoTool::scale: {
					const float alpha = state.active == handle ? 1.0f : gizmo_layout::axisAlpha(axes[i], state.view_dir);
					if (alpha <= 0.0f) {
						break;
					}
					const float factor = state.active == handle ? state.drag_scale_factor : 1.0f;
					const glm::vec3 end = origin + axes[i] * gizmo_layout::k_shaft_length * factor * scale;
					addLine(out, origin, end, withAlpha(color, alpha), width);
					addCube(out, end, axes, gizmo_layout::k_scale_head_half_size * scale, withAlpha(color, alpha));
					break;
				}
				case GizmoTool::rotate: {
					addRotateRing(out, origin, axes[i], gizmo_layout::k_ring_radius * scale, state.view_dir, color, width);
					break;
				}
				default: break;
			}
		}

		const glm::vec4 center_color = colorOf(GizmoHandle::center, state, gizmo_palette::k_center);
		switch (state.tool) {
			case GizmoTool::translate: {
				// the three plane squares, each in the color of the axis it's
				// perpendicular to (XY is blue, like Z), spanning k_plane_offset to k_plane_offset + k_plane_size
				const struct {
					GizmoHandle handle;
					int a;
					int b;
				} planes[3] = {
				  {GizmoHandle::plane_xy, 0, 1},
          {GizmoHandle::plane_yz, 1, 2},
          {GizmoHandle::plane_xz, 0, 2}
				};

				const float middle = (gizmo_layout::k_plane_offset + (gizmo_layout::k_plane_size * 0.5f)) * scale;
				const float half = gizmo_layout::k_plane_size * 0.5f * scale;
				for (const auto& plane : planes) {
					if (!shows(plane.handle)) {
						continue;
					}
					// squares fade out as they turn edge-on, unless being dragged
					const float alpha = state.active == plane.handle
					                        ? 1.0f
					                        : gizmo_layout::planeAlpha(glm::cross(axes[plane.a], axes[plane.b]), state.view_dir);
					if (alpha <= 0.0f) {
						continue;
					}
					const glm::vec4 base = k_axis_colors[3 - plane.a - plane.b];    // the axis not in the plane
					const glm::vec3 center = origin + (axes[plane.a] + axes[plane.b]) * middle;
					addQuad(out, center, axes[plane.a] * half, axes[plane.b] * half, withAlpha(colorOf(plane.handle, state, base), alpha));
				}

				// screen-facing center ring with a dot, sized in pixels
				if (!shows(GizmoHandle::center)) {
					break;
				}
				const float ring_radius = gizmo_layout::k_center_ring_radius_px * world_per_px;
				addCircle(out, origin, state.camera_right, state.camera_up, ring_radius, k_center_ring_segments, center_color, width);
				if (state.snapping) {
					// snapping on: four ticks outside the ring, at 0, 90, 180 and 270 degrees
					const float tick_end = ring_radius + (gizmo_layout::k_snap_tick_length_px * world_per_px);
					const glm::vec3 directions[4] = {state.camera_right, state.camera_up, -state.camera_right, -state.camera_up};
					for (const glm::vec3& direction : directions) {
						addLine(out, origin + direction * ring_radius, origin + direction * tick_end, center_color, width);
					}
				}
				addDisc(
				    out,
				    origin,
				    state.camera_right,
				    state.camera_up,
				    gizmo_layout::k_center_dot_radius_px * world_per_px,
				    k_center_ring_segments,
				    center_color
				);
				break;
			}
			case GizmoTool::rotate: {
				// white ring facing the camera, for rotating around the view direction
				if (!shows(GizmoHandle::center)) {
					break;
				}
				addCircle(
				    out,
				    origin,
				    state.camera_right,
				    state.camera_up,
				    gizmo_layout::k_ring_radius * gizmo_layout::k_screen_ring_scale * scale,
				    gizmo_layout::k_ring_segments,
				    colorOf(GizmoHandle::center, state, gizmo_palette::k_white),
				    width
				);
				break;
			}
			case GizmoTool::scale: {
				if (shows(GizmoHandle::center)) {
					addBall(out, origin, axes, gizmo_layout::k_scale_ball_radius * scale, center_color);
				}
				break;
			}
			default: break;
		}

		if (dragging) {
			addDragFeedback(state, axes, world_per_px, out);
		}
	}

	// size dots draw even when the transform gizmo is hidden (select tool):
	// three world-aligned circles, the wire sphere debug draw used to make.
	// a transform drag hides them along with the rest of the gizmo
	const float dot_radius = gizmo_layout::k_size_dot_half_size * scale;
	for (uint32_t i = 0; i < state.size_handle_count && i < state.size_handles.size() && !dragging; ++i) {
		const auto& dot = state.size_handles[i];
		const glm::vec4 color = colorOf(dot.handle, state, gizmo_palette::k_center);
		const glm::vec3 x {1, 0, 0};
		const glm::vec3 y {0, 1, 0};
		const glm::vec3 z {0, 0, 1};
		addCircle(out, dot.world_position, x, y, dot_radius, k_size_dot_segments, color, width);
		addCircle(out, dot.world_position, y, z, dot_radius, k_size_dot_segments, color, width);
		addCircle(out, dot.world_position, x, z, dot_radius, k_size_dot_segments, color, width);
	}
}

void Workspace::buildGizmo(editor::GizmoDrawList& out) const {
	out.clear();
	const GizmoRenderState state = gizmoRenderState();
	if (!state.visible && state.size_handle_count == 0) {
		return;
	}
	buildGizmoDrawList(state, out);
}

void Workspace::drawGizmo() const {
	auto* viewport = services::get<editor::IViewport>();
	const bool gizmo_pass = viewport != nullptr && viewport->supportsGizmoPass();
	if (!gizmo_pass && !debug::enabled()) {
		return;
	}

	// rebuilt every frame into the same list so its vectors keep their capacity;
	// the renderer copies it during setGizmoDrawList()
	buildGizmo(m_gizmo_draw_list);
	if (gizmo_pass) {
		viewport->setGizmoDrawList(&m_gizmo_draw_list);
	} else {
		editor::drawGizmoFallback(m_gizmo_draw_list);
	}
}

}
