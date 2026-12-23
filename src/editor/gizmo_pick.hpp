/**
 * @file gizmo_pick.hpp
 * @author Xein
 * @date 21 Dec 2026
 * @api EDITOR_API
 *
 * @brief Projects the gizmo to the screen and finds the handle under a pixel
 *
 * Hit areas are measured in pixels on screen, from the gizmo_layout
 * constants the builder draws with: a shaft is grabbed within
 * `k_shaft_hit_px / 2` of its projected line, a ring within `k_ring_hit_px / 2`,
 * the center within `k_center_hit_px` of the projected origin, and a plane
 * square inside its projected corners. Workspace::gizmoUpdateHover() calls
 * pickGizmoHandle() with the mouse position; the tests call it directly.
 *
 * @ingroup api_editor_native
 */

#pragma once

#include "camera_view.hpp"
#include "gizmo_layout.hpp"

#include <glm/glm.hpp>
#include <glm/gtc/quaternion.hpp>
#include <optional>

namespace toast {

/**
 * @brief How the camera sees the gizmo this frame: enough to go from world to pixels and back
 * @ingroup api_editor_native
 */
struct GizmoProjection {
	/**
	 * @brief Projects a world point to viewport pixels
	 * @param world  Point
	 * @return Pixels from the top-left corner, +Y down; empty with an empty viewport or when the point is nearer than the
	 *         near plane and so isn't drawn (for an orthographic camera that's editor::orthographicNear(), behind the
	 *         camera position)
	 */
	[[nodiscard]]
	auto toPixels(const glm::vec3& world) const -> std::optional<glm::vec2> {
		if (viewport_size.x <= 0.0f || viewport_size.y <= 0.0f) {
			return std::nullopt;
		}
		const glm::vec4 clip = view_projection * glm::vec4(world, 1.0f);
		// reversed-Z: in front of the near plane is depth 1 and over, which the renderer clips
		if (clip.w <= 1e-6f || clip.z > clip.w) {
			return std::nullopt;
		}
		const glm::vec2 ndc = glm::vec2(clip) / clip.w;
		return glm::vec2((ndc.x + 1.0f) * 0.5f * viewport_size.x, (ndc.y + 1.0f) * 0.5f * viewport_size.y);
	}

	/// The camera's projection times view, as editor::projection() and editor::view() build them
	glm::mat4 view_projection {1.0f};
	/// Viewport size in pixels
	glm::vec2 viewport_size {0.0f};
	/// Unit direction from the camera to the gizmo; the camera's forward when orthographic
	glm::vec3 view_dir {0.0f, 1.0f, 0.0f};
	/// Camera right, unit length
	glm::vec3 right {1.0f, 0.0f, 0.0f};
	/// Camera up, unit length
	glm::vec3 up {0.0f, 0.0f, 1.0f};
	/// World size of one pixel at the gizmo origin; 0 when the viewport is empty
	float world_per_px = 0.0f;
};

/**
 * @brief Builds the projection data for a gizmo at @p origin
 * @param camera         Viewport camera
 * @param viewport_size  Viewport size in pixels
 * @param origin         Gizmo origin
 * @return The projection; `world_per_px` is 0 when the viewport is empty or the origin is behind the camera
 */
[[nodiscard]]
inline auto gizmoProjection(const editor::CameraView& camera, glm::vec2 viewport_size, const glm::vec3& origin)
    -> GizmoProjection {
	GizmoProjection out;
	out.viewport_size = viewport_size;
	const float aspect = viewport_size.y > 0.0f ? viewport_size.x / viewport_size.y : 1.0f;
	out.view_projection = editor::projection(camera, aspect) * editor::view(camera);

	const glm::vec3 forward = editor::forward(camera);
	out.up = editor::up(camera);
	out.right = glm::normalize(glm::cross(forward, out.up));
	const glm::vec3 to_origin = origin - camera.position;
	const bool perspective = camera.projection == editor::Projection::perspective;
	out.view_dir = perspective && glm::length(to_origin) > 1e-5f ? glm::normalize(to_origin) : forward;

	// one meter along camera right at the origin, measured on screen
	const auto a = out.toPixels(origin);
	const auto b = out.toPixels(origin + out.right);
	if (a.has_value() && b.has_value() && glm::distance(*a, *b) > 1e-6f) {
		out.world_per_px = 1.0f / glm::distance(*a, *b);
	}
	return out;
}

/**
 * @brief Finds the gizmo handle under a pixel
 *
 * For move and scale the center wins outright within `k_center_hit_px` of
 * the projected origin. Otherwise the closest shaft, ring or plane square on
 * screen within its hit band wins (for rotate the white screen-space ring
 * competes on distance like the axis rings); a ring's far half counts as
 * further away than its near half. An
 * axis whose gizmo_layout::axisAlpha() is 0, or a plane square whose
 * gizmo_layout::planeAlpha() is 0, is never hit.
 *
 * @param tool         Active tool; volume faces picks as move, select and ruler pick nothing
 * @param projection   The camera, from gizmoProjection()
 * @param origin       Gizmo origin
 * @param orientation  Gizmo axes
 * @param scale        Gizmo scale (Workspace::gizmoScale()), the world size of one gizmo unit
 * @param mouse_px     Cursor in viewport pixels
 * @return The handle, or GizmoHandle::none
 */
EDITOR_API auto pickGizmoHandle(
    GizmoTool tool, const GizmoProjection& projection, const glm::vec3& origin, const glm::quat& orientation, float scale,
    glm::vec2 mouse_px
) -> GizmoHandle;

}
