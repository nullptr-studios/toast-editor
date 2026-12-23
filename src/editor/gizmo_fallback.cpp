/**
 * @file gizmo_fallback.cpp
 *
 * @ingroup api_editor_native
 */

#include "gizmo_builder.hpp"

#include <array>
#include <cstddef>
#include <toast/debug/draw.hpp>
#include <vector>

namespace editor {

namespace _detail {

/// Two normals closer than this (as a dot product) count as the same plane
constexpr float k_coplanar_dot = 0.999f;

/// An undirected triangle edge
struct Edge {
	glm::vec3 a;    ///< One end
	glm::vec3 b;    ///< The other
};

/// An edge already drawn, with the color it was drawn in
struct DrawnEdge {
	Edge edge;          ///< The edge
	glm::vec4 color;    ///< Its triangle's color
};

/**
 * @brief Tells whether two edges join the same two points, in either direction
 * @param x  An edge
 * @param y  Another
 * @return True when they coincide
 */
static auto sameEdge(const Edge& x, const Edge& y) -> bool {
	return (x.a == y.a && x.b == y.b) || (x.a == y.b && x.b == y.a);
}

/**
 * @brief Lists a triangle's three edges
 * @param t  Triangle
 * @return Edges ab, bc and ca
 */
static auto edgesOf(const GizmoTriangle& t) -> std::array<Edge, 3> {
	return {
	  Edge {t.a, t.b},
     Edge {t.b, t.c},
     Edge {t.c, t.a}
	};
}

}

using namespace _detail;

void drawGizmoFallback(const GizmoDrawList& list) {
	const toast::debug::Style style {.depth_test = false};

	for (const GizmoLine& line : list.lines) {
		toast::debug::line(line.a, line.b, line.color, style);
	}

	// triangles become their outline: an edge shared with a coplanar
	// neighbor is inside a flat face (a quad's diagonal) and is skipped,
	// and an edge two faces share is drawn once. The scan is quadratic; a
	// gizmo list holds at most a few hundred triangles (the scale gizmo's
	// center ball is the biggest part), which is still cheap for a fallback
	std::vector<DrawnEdge> drawn;
	drawn.reserve(list.triangles.size() * 3);
	for (std::size_t i = 0; i < list.triangles.size(); ++i) {
		const GizmoTriangle& triangle = list.triangles[i];
		for (const Edge& edge : edgesOf(triangle)) {
			bool interior = false;
			for (std::size_t j = 0; j < list.triangles.size() && !interior; ++j) {
				const GizmoTriangle& other = list.triangles[j];
				// only the same shape counts: another part of the same color; points of
				// unrelated parts can coincide exactly without forming a flat face
				if (j == i || other.color != triangle.color || glm::dot(other.normal, triangle.normal) < k_coplanar_dot) {
					continue;
				}
				for (const Edge& candidate : edgesOf(other)) {
					interior = interior || sameEdge(edge, candidate);
				}
			}
			if (interior) {
				continue;
			}
			// dedupe within one color too, so two different parts never hide each other's edge
			bool repeated = false;
			for (const DrawnEdge& previous : drawn) {
				repeated = repeated || (previous.color == triangle.color && sameEdge(edge, previous.edge));
			}
			if (repeated) {
				continue;
			}
			drawn.push_back({.edge = edge, .color = triangle.color});
			toast::debug::line(edge.a, edge.b, triangle.color, style);
		}
	}

	for (const GizmoLabel& label : list.labels) {
		toast::debug::text(label.anchor, label.text, toast::debug::white, style);
	}
}

}
