/**
 * @file gizmo_pick.cpp
 *
 * Every handle is projected to pixels and measured there, so the hit bands
 * are the same width however the gizmo is turned or how far away it is. The
 * shapes tested are the ones buildGizmoDrawList() draws (gizmo_draw.cpp).
 *
 * @ingroup api_editor_native
 */

#include "gizmo_pick.hpp"

#include <array>
#include <cmath>
#include <cstddef>
#include <glm/gtc/constants.hpp>
#include <limits>
#include <optional>
#include <tuple>

namespace toast {

namespace _detail {

/// Axis handles in X, Y, Z order, to index by axis
constexpr std::array<GizmoHandle, 3> k_axis_handles {GizmoHandle::axis_x, GizmoHandle::axis_y, GizmoHandle::axis_z};

/**
 * @brief The best handle found so far, with how far from the cursor it is on screen
 * @ingroup api_editor_native
 */
struct Candidate {
	/**
	 * @brief Keeps the offered handle if it scores lower
	 * @param other_handle  Handle to offer
	 * @param other_score   Its score
	 */
	void offer(GizmoHandle other_handle, float other_score) {
		if (other_score < score) {
			handle = other_handle;
			score = other_score;
		}
	}

	/// Handle, or none
	GizmoHandle handle = GizmoHandle::none;
	/// Pixels from the cursor, plus any penalty; lower wins
	float score = std::numeric_limits<float>::max();
};

/**
 * @brief Distance from a point to a 2D segment
 * @param p  Point
 * @param a  Segment start
 * @param b  Segment end
 * @return Pixels
 */
static auto distanceToSegment(glm::vec2 p, glm::vec2 a, glm::vec2 b) -> float {
	const glm::vec2 ab = b - a;
	const float length_squared = glm::dot(ab, ab);
	const float t = length_squared > 1e-12f ? glm::clamp(glm::dot(p - a, ab) / length_squared, 0.0f, 1.0f) : 0.0f;
	return glm::distance(p, a + ab * t);
}

/**
 * @brief Distance on screen from the cursor to a world-space segment
 * @param projection  Camera
 * @param mouse       Cursor, pixels
 * @param a           Segment start, world
 * @param b           Segment end, world
 * @return Pixels; empty when either end is nearer than the near plane (see GizmoProjection::toPixels())
 */
static auto screenDistance(const GizmoProjection& projection, glm::vec2 mouse, const glm::vec3& a, const glm::vec3& b)
    -> std::optional<float> {
	const auto pa = projection.toPixels(a);
	const auto pb = projection.toPixels(b);
	if (!pa.has_value() || !pb.has_value()) {
		return std::nullopt;
	}
	return distanceToSegment(mouse, *pa, *pb);
}

/**
 * @brief Tests a point against a convex quad, either winding
 * @param p        Point
 * @param corners  Corners in order around the quad
 * @return True inside or on an edge
 */
static auto insideQuad(glm::vec2 p, const std::array<glm::vec2, 4>& corners) -> bool {
	bool any_positive = false;
	bool any_negative = false;
	for (std::size_t i = 0; i < corners.size(); ++i) {
		const glm::vec2 a = corners[i];
		const glm::vec2 b = corners[(i + 1) % corners.size()];
		const float cross = ((b.x - a.x) * (p.y - a.y)) - ((b.y - a.y) * (p.x - a.x));
		any_positive = any_positive || cross > 0.0f;
		any_negative = any_negative || cross < 0.0f;
	}
	return !(any_positive && any_negative);
}

/**
 * @brief Scores the cursor against a ring drawn as `k_ring_segments` lines
 * @param projection  Camera
 * @param mouse       Cursor, pixels
 * @param center      Ring center
 * @param u           Unit vector in the ring's plane
 * @param v           Second unit vector in the plane
 * @param radius      Radius, world
 * @param far_penalty Added to the score of a segment on the far half, so the near half wins where both are close
 * @return The best score within `k_ring_hit_px / 2`, or empty
 */
static auto ringScore(
    const GizmoProjection& projection, glm::vec2 mouse, const glm::vec3& center, const glm::vec3& u, const glm::vec3& v,
    float radius, float far_penalty
) -> std::optional<float> {
	constexpr int segments = gizmo_layout::k_ring_segments;
	std::optional<float> best;
	glm::vec3 previous = center + u * radius;
	for (int s = 1; s <= segments; ++s) {
		const float angle = glm::two_pi<float>() * static_cast<float>(s) / static_cast<float>(segments);
		const glm::vec3 next = center + (u * std::cos(angle) + v * std::sin(angle)) * radius;
		const auto distance = screenDistance(projection, mouse, previous, next);
		if (distance.has_value() && *distance <= gizmo_layout::k_ring_hit_px * 0.5f) {
			const bool far_half = glm::dot((previous + next) * 0.5f - center, projection.view_dir) > 0.0f;
			const float score = *distance + (far_half ? far_penalty : 0.0f);
			if (!best.has_value() || score < *best) {
				best = score;
			}
		}
		previous = next;
	}
	return best;
}

}

using namespace _detail;

auto pickGizmoHandle(
    GizmoTool tool, const GizmoProjection& projection, const glm::vec3& origin, const glm::quat& orientation, float scale,
    glm::vec2 mouse_px
) -> GizmoHandle {
	using namespace gizmo_layout;

	const auto center_px = projection.toPixels(origin);
	if (!center_px.has_value()) {
		return GizmoHandle::none;
	}
	const std::array<glm::vec3, 3> axes {
	  orientation * glm::vec3(1, 0, 0), orientation * glm::vec3(0, 1, 0), orientation * glm::vec3(0, 0, 1)
	};
	Candidate best;

	switch (tool) {
		case GizmoTool::translate:
		case GizmoTool::volume_faces:
		case GizmoTool::scale: {
			// the center wins outright: it sits where all three axes meet, and
			// without this priority you could never grab it
			if (glm::distance(mouse_px, *center_px) <= k_center_hit_px) {
				return GizmoHandle::center;
			}

			// a shaft is the line from the origin to the end of its head
			const bool move = tool != GizmoTool::scale;
			const float length = (move ? k_shaft_length + k_head_length : k_shaft_length + (2.0f * k_scale_head_half_size)) * scale;
			for (std::size_t i = 0; i < axes.size(); ++i) {
				if (axisAlpha(axes[i], projection.view_dir) <= 0.0f) {
					continue;
				}
				const auto distance = screenDistance(projection, mouse_px, origin, origin + (axes[i] * length));
				if (distance.has_value() && *distance <= k_shaft_hit_px * 0.5f) {
					best.offer(k_axis_handles[i], *distance);
				}
			}

			if (move) {
				// inside the projected square counts as right on it
				const std::array<std::tuple<GizmoHandle, int, int>, 3> planes {
				  {{GizmoHandle::plane_xy, 0, 1}, {GizmoHandle::plane_yz, 1, 2}, {GizmoHandle::plane_xz, 0, 2}}
				};
				const float lo = k_plane_offset * scale;
				const float hi = (k_plane_offset + k_plane_size) * scale;
				for (const auto& [handle, a, b] : planes) {
					// a square seen edge-on collapses onto the shafts; it fades out and stops grabbing
					if (planeAlpha(glm::cross(axes[a], axes[b]), projection.view_dir) <= 0.0f) {
						continue;
					}
					const glm::vec3 corners_world[4] = {
					  origin + (axes[a] * lo) + (axes[b] * lo),
					  origin + (axes[a] * hi) + (axes[b] * lo),
					  origin + (axes[a] * hi) + (axes[b] * hi),
					  origin + (axes[a] * lo) + (axes[b] * hi),
					};
					std::array<glm::vec2, 4> corners {};
					bool visible = true;
					for (std::size_t c = 0; c < corners.size() && visible; ++c) {
						const auto px = projection.toPixels(corners_world[c]);
						visible = px.has_value();
						corners[c] = px.value_or(glm::vec2(0.0f));
					}
					if (visible && insideQuad(mouse_px, corners)) {
						best.offer(handle, 0.0f);
					}
				}
			}
			break;
		}
		case GizmoTool::rotate: {
			// the white screen-space ring competes on distance like the axis
			// rings: with a wide FOV or a small viewport their bands overlap,
			// and the nearer line has to win
			if (const auto score = ringScore(
			        projection, mouse_px, origin, projection.right, projection.up, k_ring_radius * k_screen_ring_scale * scale, 0.0f
			    )) {
				best.offer(GizmoHandle::center, *score);
			}
			for (std::size_t i = 0; i < axes.size(); ++i) {
				const auto [u, v] = ringBasis(axes[i]);
				if (const auto score = ringScore(projection, mouse_px, origin, u, v, k_ring_radius * scale, k_ring_hit_px)) {
					best.offer(k_axis_handles[i], *score);
				}
			}
			break;
		}
		default: break;
	}

	return best.handle;
}

}
