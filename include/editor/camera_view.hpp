/**
 * @file camera_view.hpp
 * @author Xein
 * @date 15 Dec 2026
 * @api EDITOR_API
 *
 * @brief The camera the editor works with: a plain view struct plus the matrix and ray helpers
 *
 * The editor never creates a renderer camera node. It keeps its own
 * editor::CameraView, hands a copy to the renderer through
 * editor::IViewport::setCameraOverride() and reads the one being drawn back
 * through editor::IViewport::activeCamera(). Everything here is header-only and
 * depends on glm alone, so a renderer extension can include it without linking
 * the editor.
 *
 * Toast Engine is Z-up and Y-forward. The projection is reversed-Z with Y pointing
 * down in clip space, which is what the Vulkan renderer in mafia-voxels draws
 * with. A renderer with a different convention still gets correct picking as
 * long as activeCamera() returns the view it really draws.
 *
 * @ingroup api_editor_sdk
 * @see @ref editor_extensions_cpp
 */

#pragma once

#define GLM_ENABLE_EXPERIMENTAL
#include <cstdint>
#include <glm/glm.hpp>
#include <glm/gtc/matrix_transform.hpp>
#include <glm/gtc/quaternion.hpp>

namespace editor {

/// Direction an unrotated camera looks along: +Y
inline constexpr glm::vec3 world_forward = {0.0f, 1.0f, 0.0f};
/// World up: +Z
inline constexpr glm::vec3 world_up = {0.0f, 0.0f, 1.0f};

/**
 * @brief World-space ray, as returned by screenPointToRay() and IWorkspace::mouseRay()
 * @ingroup api_editor_sdk
 */
struct Ray {
	glm::vec3 origin {0.0f};                   ///< Start point, the camera position for picking rays
	glm::vec3 direction {0.0f, 1.0f, 0.0f};    ///< Unit direction
};

/**
 * @brief How a CameraView projects the world onto the screen
 * @ingroup api_editor_sdk
 */
enum class Projection : uint8_t {
	perspective,     ///< Perspective projection driven by CameraView::fov
	orthographic,    ///< Parallel projection driven by CameraView::ortho_height
};

/**
 * @brief Position, rotation and lens of a camera, with no renderer behind it
 *
 * The editor's fly and orbit cameras write into one of these every frame and
 * pass it to IViewport::setCameraOverride(). The renderer copies it, so the
 * struct can live on the stack.
 *
 * The planes are called `near_plane` and `far_plane` because `near` and `far`
 * are macros in the Windows headers.
 *
 * @ingroup api_editor_sdk
 */
struct CameraView {
	glm::vec3 position {0.0f};                          ///< World position
	glm::quat rotation {1.0f, 0.0f, 0.0f, 0.0f};        ///< World rotation; identity looks down +Y with +Z up
	Projection projection = Projection::perspective;    ///< Perspective or orthographic
	float fov = 70.0f;                                  ///< Vertical field of view in degrees, used by the perspective projection
	float ortho_height = 10.0f;                         ///< Meters visible vertically, used by the orthographic projection
	float near_plane = 0.01f;                           ///< Near clip distance in meters
	float far_plane = 5000.0f;                          ///< Far clip distance in meters
};

/**
 * @brief Returns the direction the camera looks along
 * @param camera  The camera
 * @return Unit vector, `rotation * world_forward`
 */
[[nodiscard]]
inline auto forward(const CameraView& camera) -> glm::vec3 {
	return camera.rotation * world_forward;
}

/**
 * @brief Returns the camera's local up direction
 * @param camera  The camera
 * @return Unit vector, `rotation * world_up`
 */
[[nodiscard]]
inline auto up(const CameraView& camera) -> glm::vec3 {
	return camera.rotation * world_up;
}

/**
 * @brief Builds the world-to-view matrix
 * @param camera  The camera
 * @return Right-handed look-at matrix
 */
[[nodiscard]]
inline auto view(const CameraView& camera) -> glm::mat4 {
	return glm::lookAt(camera.position, camera.position + forward(camera), up(camera));
}

/**
 * @brief Returns where an orthographic camera really clips in front, as a signed distance along forward()
 *
 * A parallel projection has no eye, so the camera position is only where the
 * view is centered. Clipping at CameraView::near_plane in front of it would
 * slice through whatever the camera sits in, and orbiting or flying into a
 * model would cut it open. So an orthographic camera clips half the far
 * distance *behind* its position instead, and everything between there and
 * CameraView::far_plane in front is drawn and pickable. near_plane is not
 * used by the orthographic projection.
 *
 * Renderers that draw a CameraView should use the same plane (mafia-voxels
 * does, in `renderer::depth::orthographicNear()`).
 *
 * @param camera  The camera; only far_plane is read
 * @return `-far_plane / 2`, a negative distance: behind the camera position
 */
[[nodiscard]]
inline auto orthographicNear(const CameraView& camera) -> float {
	return -0.5f * camera.far_plane;
}

/**
 * @brief Builds the projection matrix the renderer draws with
 *
 * Reversed-Z (the near plane maps to depth 1, the far plane to 0), zero-to-one
 * depth range and Y flipped for Vulkan's downward clip space.
 *
 * An orthographic camera shows CameraView::ortho_height meters vertically and
 * `ortho_height * aspect` meters horizontally, from orthographicNear() behind
 * the camera position to CameraView::far_plane in front of it.
 *
 * @param camera  The camera; projection, fov, ortho_height and the planes are read
 * @param aspect  Viewport width divided by height
 * @return Projection matrix
 */
[[nodiscard]]
inline auto projection(const CameraView& camera, float aspect) -> glm::mat4 {
	glm::mat4 proj;
	if (camera.projection == Projection::orthographic) {
		const float half_height = camera.ortho_height * 0.5f;
		const float half_width = half_height * aspect;
		// far and near swapped for reversed-Z
		proj = glm::orthoRH_ZO(-half_width, half_width, -half_height, half_height, camera.far_plane, orthographicNear(camera));
	} else {
		proj = glm::perspectiveRH_ZO(glm::radians(camera.fov), aspect, camera.far_plane, camera.near_plane);
	}
	proj[1][1] *= -1.0f;
	return proj;
}

/**
 * @brief Turns a pixel in the viewport into a world-space picking ray
 *
 * The editor uses this for gizmo hover, click picking and the ruler. Pixels
 * are measured from the top-left corner, the same space the
 * `WindowMousePosition` events from the viewport use.
 *
 * @param camera         The camera being drawn, usually IViewport::activeCamera()
 * @param screen_px      Mouse position in viewport pixels
 * @param viewport_size  Viewport size in pixels, usually IViewport::size()
 * @return For a perspective camera, a ray from the camera position; for an orthographic one, a ray along forward() that
 *         starts on the orthographicNear() plane, behind the camera, so it reaches everything drawn; for an empty
 *         viewport, the camera's forward ray instead of a NaN
 *
 * @code
 * if (auto* viewport = toast::services::get<editor::IViewport>()) {
 *     if (auto camera = viewport->activeCamera()) {
 *         editor::Ray ray = editor::screenPointToRay(*camera, mouse, viewport->size());
 *     }
 * }
 * @endcode
 */
[[nodiscard]]
inline auto screenPointToRay(const CameraView& camera, glm::vec2 screen_px, glm::vec2 viewport_size) -> Ray {
	if (viewport_size.x <= 0.0f || viewport_size.y <= 0.0f) {
		return {camera.position, forward(camera)};
	}
	const glm::vec2 ndc {((2.0f * screen_px.x) / viewport_size.x) - 1.0f, ((2.0f * screen_px.y) / viewport_size.y) - 1.0f};
	const glm::mat4 inv_view_proj = glm::inverse(projection(camera, viewport_size.x / viewport_size.y) * view(camera));
	// reversed z puts the near plane at depth one
	glm::vec4 near_point = inv_view_proj * glm::vec4(ndc.x, ndc.y, 1.0f, 1.0f);
	glm::vec4 far_point = inv_view_proj * glm::vec4(ndc.x, ndc.y, 0.0f, 1.0f);
	near_point /= near_point.w;
	far_point /= far_point.w;
	if (camera.projection == Projection::orthographic) {
		return {glm::vec3(near_point), forward(camera)};
	}
	return {camera.position, glm::normalize(glm::vec3(far_point) - glm::vec3(near_point))};
}

}
