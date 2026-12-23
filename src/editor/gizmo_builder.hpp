/**
 * @file gizmo_builder.hpp
 * @author Xein
 * @date 21 Dec 2026
 * @api EDITOR_API
 *
 * @brief Turns the gizmo's state into an editor::GizmoDrawList, and draws a list through debug lines
 *
 * Workspace::drawGizmo() computes a GizmoRenderState, builds the list with
 * buildGizmoDrawList() and either hands it to a renderer with a gizmo pass
 * or draws it with editor::drawGizmoFallback(). Both functions are free and
 * take plain data, so the tests can run them without a workspace.
 *
 * @ingroup api_editor_native
 */

#pragma once

#include "gizmo_draw_list.hpp"
#include "gizmo_layout.hpp"

#include <array>
#include <cstddef>
#include <cstdint>
#include <glm/glm.hpp>
#include <glm/gtc/quaternion.hpp>

namespace toast {

/// Gizmo colors, from the editor palette (app/Resources/EditorColors.axaml)
namespace gizmo_palette {

/**
 * @brief Converts a `0xRRGGBB` color to opaque RGBA floats
 * @param hex  The color, as in the palette file
 * @return RGBA in 0 to 1, alpha 1
 */
constexpr auto rgb(uint32_t hex) noexcept -> glm::vec4 {
	return {
	  static_cast<float>((hex >> 16) & 0xFF) / 255.0f,
	  static_cast<float>((hex >> 8) & 0xFF) / 255.0f,
	  static_cast<float>(hex & 0xFF) / 255.0f,
	  1.0f
	};
}

/// X axis: the palette's `Red`, `#ff1659`
inline constexpr glm::vec4 k_red = rgb(0xff1659);
/// Y axis: the palette's `Green`, `#00ff40`
inline constexpr glm::vec4 k_green = rgb(0x00ff40);
/// Z axis: the palette's `Blue`, `#29adff`
inline constexpr glm::vec4 k_blue = rgb(0x29adff);
/// Hovered and dragged handles: the palette's `Yellow`, `#ffec27`
inline constexpr glm::vec4 k_yellow = rgb(0xffec27);
/// Center ring, center ball and size dots: light gray
inline constexpr glm::vec4 k_center = {0.9f, 0.9f, 0.9f, 1.0f};
/// The rotate gizmo's screen-space ring, its wedge, and a drag's delta line and start dot: white
inline constexpr glm::vec4 k_white = {1.0f, 1.0f, 1.0f, 1.0f};

}

/**
 * @brief A size handle dot, ready to draw and pick
 * @ingroup api_editor_native
 */
struct GizmoSizeHandlePoint {
	glm::vec3 world_position {0.0f};           ///< Dot position
	GizmoHandle handle = GizmoHandle::none;    ///< Which handle it is
};

/// At most two size dots per axis
inline constexpr std::size_t k_max_gizmo_size_handles = 6;

/**
 * @brief Everything the gizmo builder needs, computed once per frame by Workspace::gizmoRenderState()
 * @ingroup api_editor_native
 */
struct GizmoRenderState {
	bool visible = false;                                                          ///< A transform gizmo is shown
	GizmoTool tool = GizmoTool::select;                                            ///< Gizmo shape; volume faces draws as move
	glm::vec3 origin {0.0f};                                                       ///< Gizmo position
	glm::quat orientation {1.0f, 0.0f, 0.0f, 0.0f};                                ///< Gizmo axes
	GizmoHandle hover = GizmoHandle::none;                                         ///< Handle under the cursor
	GizmoHandle active = GizmoHandle::none;                                        ///< Handle being dragged
	float drag_scale_factor = 1.0f;                                                ///< Live scale factor

	std::array<GizmoSizeHandlePoint, k_max_gizmo_size_handles> size_handles {};    ///< Size dots
	uint32_t size_handle_count = 0;                                                ///< Dots in use
	float size_handle_scale = 1.0f;                                                ///< Gizmo scale, for every part

	glm::vec3 view_dir {0.0f};    ///< Unit direction from the camera to the gizmo; zero when unknown, which fades nothing
	glm::vec3 camera_right {1.0f, 0.0f, 0.0f};    ///< Camera right, for the screen-facing rings
	glm::vec3 camera_up {0.0f, 0.0f, 1.0f};       ///< Camera up, for the screen-facing rings
	float world_per_px = 0.0f;                    ///< World size of one pixel at the gizmo; 0 uses 1/100 of a gizmo unit

	glm::vec3 drag_start_origin {0.0f};           ///< Where the gizmo origin was when a move drag began; the delta line starts here
	glm::vec3 drag_axis {0.0f};                   ///< Axis a rotate drag turns around, unit length
	float drag_start_angle = 0.0f;    ///< Where a rotate drag began, in radians in gizmo_layout::ringBasis() of `drag_axis`
	float drag_angle = 0.0f;          ///< Angle swept so far by a rotate drag, in radians, snapped
	bool snapping = false;            ///< Snapping is on for the current tool; the move center ring shows tick marks
	bool show_labels = true;          ///< Draw the numeric label while dragging; `gizmo.show_labels`
	float line_width_px = gizmo_layout::k_shaft_width_px;    ///< Width of every gizmo line, in pixels; `gizmo.line_width_px`
};

/**
 * @brief Appends the gizmo and size dots described by @p state to @p out
 *
 * Shapes and proportions come from gizmo_layout, times `state.size_handle_scale`
 * for gizmo units and `state.world_per_px` for pixel sizes:
 * - move: a thin shaft and a solid cone per axis, three plane squares about
 *   60% of the way out, and a screen-facing center ring with a dot;
 * - rotate: one ring per axis, its half away from the camera 40% darker, and a
 *   white screen-facing ring at `k_screen_ring_scale` times the ring radius;
 * - scale: a thin line and a cube per axis, the dragged one stretched by
 *   `drag_scale_factor`, and a ball at the center;
 * - size dots: three circles each, drawn whether or not the transform gizmo is visible.
 *
 * Axes use the palette colors, plane squares the mix of their two axes. The
 * handle being dragged, or hovered while nothing is dragged, turns yellow.
 * A move or scale axis turned towards the camera fades out by
 * gizmo_layout::axisAlpha(), and a plane square turned edge-on by
 * gizmo_layout::planeAlpha(); neither is emitted once that reaches 0. The
 * handle in `state.active` never fades.
 * Every line, the dotted delta line included, carries `state.line_width_px`.
 *
 * With snapping on (`state.snapping`), the move center ring gets four tick
 * marks, `k_snap_tick_length_px` long, at 0, 90, 180 and 270 degrees.
 *
 * While a transform handle is dragged (`state.active` set, not a size dot),
 * only that handle is drawn, in yellow; the other handles and the size dots
 * hide until the drag ends. The drag adds:
 * - a dotted white delta line from where the drag began to where it is now,
 *   with a `2 * k_delta_dot_radius_px` dot at its start: from
 *   `drag_start_origin` for move, from the cube's rest position for scale
 *   (above the ball for uniform scale), and from the center to the grabbed
 *   point's new place on the ring for rotate;
 * - for rotate, a wedge over `drag_angle` from `drag_start_angle` around
 *   `drag_axis`, in the ring's axis color (white for the screen ring) at
 *   `k_wedge_alpha`, at least `k_wedge_min_segments` triangles;
 * - unless `state.show_labels` is off, one label at the gizmo origin, offset
 *   by `k_label_offset_x_px`, `k_label_offset_y_px`, with gizmo_labels text.
 *
 * @param state  Gizmo state
 * @param out    List to append to; not cleared first
 */
EDITOR_API void buildGizmoDrawList(const GizmoRenderState& state, editor::GizmoDrawList& out);

}

namespace editor {

/**
 * @brief Draws a gizmo list through `toast::debug`, for renderers without a gizmo pass
 *
 * Lines become `debug::line`, triangles their three edges, labels
 * `debug::text`, all with depth testing off. An edge two coplanar triangles
 * share (a quad's diagonal) is skipped, and an edge already drawn isn't drawn
 * again, so cubes and squares come out as the outlines they used to be.
 *
 * @param list  The gizmo to draw
 */
EDITOR_API void drawGizmoFallback(const GizmoDrawList& list);

}
