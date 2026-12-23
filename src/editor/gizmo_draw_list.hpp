/**
 * @file gizmo_draw_list.hpp
 * @author Xein
 * @date 21 Dec 2026
 * @api EDITOR_API
 *
 * @brief editor::GizmoDrawList, the renderer-neutral shape of the transform gizmo for one frame
 *
 * The editor builds the gizmo (arrows, rings, cubes, plane squares, size
 * dots and labels) as plain world-space lines, triangles and labels, and
 * hands the list to the renderer through editor::IViewport::setGizmoDrawList().
 * Anything that faces the camera (rings, discs) is already turned towards it
 * when the list is built, so a renderer only has to draw what it gets:
 * lines as screen-thickness strips, triangles flat shaded with their normal,
 * labels as screen-space text.
 *
 * A renderer that doesn't draw the list leaves editor::IViewport::supportsGizmoPass()
 * at false. The editor then draws the same list through `toast::debug` lines.
 *
 * Header-only, glm and the standard library only.
 *
 * @ingroup api_editor_sdk
 * @see @ref editor_extensions_cpp
 */

#pragma once

#include <glm/glm.hpp>
#include <string>
#include <vector>

namespace editor {

/**
 * @brief A world-space line segment with a thickness in pixels
 * @ingroup api_editor_sdk
 */
struct GizmoLine {
	glm::vec3 a {0.0f};        ///< Start, world space
	glm::vec3 b {0.0f};        ///< End, world space
	glm::vec4 color {1.0f};    ///< RGBA
	float width_px = 2.f;      ///< Thickness on screen, in pixels
	bool dotted = false;       ///< Draw dashed, as for the line from a drag's start to where the node is now
};

/**
 * @brief A filled world-space triangle, flat shaded with its normal
 *
 * The corners wind counter-clockwise seen from the side the normal points to.
 *
 * @ingroup api_editor_sdk
 */
struct GizmoTriangle {
	glm::vec3 a {0.0f};         ///< First corner, world space
	glm::vec3 b {0.0f};         ///< Second corner
	glm::vec3 c {0.0f};         ///< Third corner
	glm::vec3 normal {0.0f};    ///< Outward unit normal, for flat lighting
	glm::vec4 color {1.0f};     ///< RGBA
};

/**
 * @brief Text pinned to a world point, such as the `1.0 m` shown while dragging
 * @ingroup api_editor_sdk
 */
struct GizmoLabel {
	glm::vec3 anchor {0.0f};       ///< World point the label follows
	glm::vec2 offset_px {0.0f};    ///< Screen offset from the projected anchor, in pixels, +Y down
	std::string text;              ///< The text
};

/**
 * @brief Everything the transform gizmo draws in one frame
 *
 * Draw order inside each vector doesn't matter. Renderers copy the list in
 * editor::IViewport::setGizmoDrawList(); the editor reuses it afterwards.
 *
 * @ingroup api_editor_sdk
 */
struct GizmoDrawList {
	/**
	 * @brief Empties all three vectors, keeping their capacity
	 */
	void clear() {
		lines.clear();
		triangles.clear();
		labels.clear();
	}

	std::vector<GizmoLine> lines;            ///< Shafts, rings, outlines
	std::vector<GizmoTriangle> triangles;    ///< Arrowheads, cubes, plane squares
	std::vector<GizmoLabel> labels;          ///< Screen-space text
};

}
