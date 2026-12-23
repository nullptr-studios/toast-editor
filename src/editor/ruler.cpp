/**
 * @file ruler.cpp
 *
 * @ingroup api_editor_native
 */

#include "ruler.hpp"

#include <glm/gtc/matrix_access.hpp>
#include <toast/debug/draw.hpp>

namespace toast {

namespace _detail {

const glm::vec4 k_color {1.0f, 0.62f, 0.12f, 1.0f};            ///< Finished segments: orange
const glm::vec4 k_preview_color {1.0f, 0.85f, 0.45f, 0.9f};    ///< The segment being placed: pale orange
constexpr float k_leg_alpha = 0.55f;                           ///< Alpha of the X/Y/Z leg lines
constexpr float k_min_length = 1e-4f;                          ///< Below this a segment gets no legs or ticks
constexpr float k_max_ticks = 40.0f;                           ///< Tick spacing grows until a segment has at most this many
constexpr float k_marker_pixels = 4.0f;                        ///< End marker radius in screen pixels
constexpr float k_tick_pixels = 5.0f;                          ///< Full tick length in screen pixels
constexpr float k_label_epsilon = 0.25f;                       ///< Label movement in pixels that's too small to resend

/**
 * @brief Returns how many meters one screen pixel covers at a point
 * @param camera    Camera
 * @param point     World point
 * @param viewport  Viewport size in pixels
 * @return Meters per pixel at that distance, from the vertical FOV
 */
static auto pixelSize(const editor::CameraView& camera, glm::vec3 point, glm::vec2 viewport) -> float {
	if (camera.projection == editor::Projection::orthographic) {
		return camera.ortho_height / std::max(viewport.y, 1.0f);
	}
	const float distance = glm::distance(camera.position, point);
	return 2.0f * distance * std::tan(glm::radians(camera.fov) * 0.5f) / std::max(viewport.y, 1.0f);
}

/**
 * @brief Picks the tick spacing for a segment
 *
 * Starts at the base and multiplies by 5, then 2, then 5 and so on
 * (0.1, 0.5, 1, 5, 10...) until there are no more than 40 ticks.
 *
 * @param length  Segment length in meters
 * @param base    Smallest spacing, the ruler snap step
 * @return Spacing in meters
 */
static auto tickStep(float length, float base) -> float {
	float step = base;
	bool by_five = true;
	while (length / step > k_max_ticks) {
		step *= by_five ? 5.0f : 2.0f;
		by_five = !by_five;
	}
	return step;
}

/**
 * @brief Projects a world point to viewport pixels
 * @param camera    Camera
 * @param viewport  Viewport size in pixels
 * @param point     World point
 * @return Pixel position with y up from the bottom, or empty behind the camera
 */
static auto project(const editor::CameraView& camera, glm::vec2 viewport, glm::vec3 point) -> std::optional<glm::vec2> {
	const glm::vec4 clip = editor::projection(camera, viewport.x / viewport.y) * editor::view(camera) * glm::vec4(point, 1.0f);
	if (clip.w <= 0.0f) {
		return std::nullopt;
	}
	const glm::vec2 ndc = glm::vec2(clip) / clip.w;
	return glm::vec2((ndc.x + 1.0f) * 0.5f * viewport.x, (ndc.y + 1.0f) * 0.5f * viewport.y);
}

/**
 * @brief Builds one segment of the `RulerChanged` event with its label at the midpoint
 * @param camera    Camera
 * @param viewport  Viewport size in pixels
 * @param a         Start
 * @param b         End
 * @return The segment; the label is hidden behind the camera or more than 64 px off screen
 */
static auto labelOf(const editor::CameraView& camera, glm::vec2 viewport, glm::vec3 a, glm::vec3 b) -> event::RulerSegment {
	event::RulerSegment out {.a = a, .b = b};
	if (const auto screen = project(camera, viewport, (a + b) * 0.5f)) {
		out.label = *screen;
		out.label_visible =
		    screen->x > -64.0f && screen->y > -64.0f && screen->x < viewport.x + 64.0f && screen->y < viewport.y + 64.0f;
	}
	return out;
}

/**
 * @brief Draws an end point as a sphere that's 4 px across whatever the distance
 * @param camera    Camera
 * @param viewport  Viewport size in pixels
 * @param point     World point
 * @param color     Color
 */
static void drawMarker(const editor::CameraView& camera, glm::vec2 viewport, glm::vec3 point, glm::vec4 color) {
	toast::debug::sphere(point, k_marker_pixels * pixelSize(camera, point, viewport), color);
}

/**
 * @brief Draws one measurement: axis legs, the line itself, ticks and end markers
 * @param camera     Camera
 * @param viewport   Viewport size in pixels
 * @param a          Start
 * @param b          End
 * @param color      Line color
 * @param base_step  Smallest tick spacing
 */
static void drawSegment(
    const editor::CameraView& camera, glm::vec2 viewport, glm::vec3 a, glm::vec3 b, glm::vec4 color, float base_step
) {
	const glm::vec3 delta = b - a;
	const float length = glm::length(delta);

	// camera right/up are the view matrix rows; with the pixel size at the
	// midpoint they let us offset and size things in screen pixels
	const glm::mat4 view = editor::view(camera);
	const glm::vec3 right = glm::normalize(glm::vec3(glm::row(view, 0)));
	const glm::vec3 up = glm::normalize(glm::vec3(glm::row(view, 1)));
	const float pixel = pixelSize(camera, (a + b) * 0.5f, viewport);

	// the X, Y and Z legs walk from a to b one axis at a time, so you can
	// read the height and run of a slanted measurement at a glance
	if (length > k_min_length) {
		const glm::vec3 x = glm::vec3(delta.x, 0.0f, 0.0f);
		const glm::vec3 y = glm::vec3(0.0f, delta.y, 0.0f);
		const glm::vec3 z = glm::vec3(0.0f, 0.0f, delta.z);
		toast::debug::line(a, a + x, {1.0f, 0.25f, 0.25f, k_leg_alpha});
		toast::debug::line(a + x, a + x + y, {0.35f, 1.0f, 0.35f, k_leg_alpha});
		toast::debug::line(a + x + y, a + x + y + z, {0.35f, 0.55f, 1.0f, k_leg_alpha});
	}

	// single pixel lines vanish on a busy surface so draw a bundle
	const std::array<glm::vec2, 5> offsets {
	  {
	   {0.0f, 0.0f},
	   {0.7f, 0.0f},
	   {-0.7f, 0.0f},
	   {0.0f, 0.7f},
	   {0.0f, -0.7f},
	   }
	};
	for (const glm::vec2 offset : offsets) {
		const glm::vec3 shift = (right * offset.x + up * offset.y) * pixel;
		toast::debug::line(a + shift, b + shift, color);
	}

	// ticks lie across the segment on the screen plane. a segment pointing
	// straight at the camera has no "across", so it gets none. ticks that
	// land on a whole meter are full length when the spacing is under 1 m,
	// the rest are half length; the last quarter step is left bare so a
	// tick doesn't sit on top of the end marker
	if (length > k_min_length) {
		const glm::vec3 direction = delta / length;
		const glm::vec3 across = glm::cross(direction, editor::forward(camera));
		if (glm::length(across) > 1e-3f) {
			const glm::vec3 tick = glm::normalize(across) * (k_tick_pixels * pixel);
			const float step = tickStep(length, base_step);
			for (int i = 1; static_cast<float>(i) * step < length - (step * 0.25f); ++i) {
				const float at = static_cast<float>(i) * step;
				const bool whole_meter = step < 1.0f && std::abs(at - std::round(at)) < 1e-3f;
				const glm::vec3 center = a + direction * at;
				const glm::vec3 half = tick * (whole_meter ? 1.0f : 0.5f);
				toast::debug::line(center - half, center + half, color);
			}
		}
	}

	drawMarker(camera, viewport, a, color);
	drawMarker(camera, viewport, b, color);
}

}

using namespace _detail;

void Ruler::place(glm::vec3 point) {
	if (!m_start.has_value()) {
		m_start = point;
		m_preview = point;
		return;
	}
	if (m_segments.size() >= k_max_segments) {
		m_segments.erase(m_segments.begin());
	}
	m_segments.push_back({.a = *m_start, .b = point});
	m_start.reset();
	m_preview.reset();
}

void Ruler::setPreview(std::optional<glm::vec3> point) {
	m_preview = point;
}

void Ruler::cancelPending() {
	m_start.reset();
	m_preview.reset();
}

void Ruler::removeLast() {
	if (m_start.has_value()) {
		cancelPending();
	} else if (!m_segments.empty()) {
		m_segments.pop_back();
	}
}

void Ruler::clear() {
	m_segments.clear();
	cancelPending();
}

auto Ruler::lockAxis(glm::vec3 point) const -> glm::vec3 {
	if (!m_start.has_value()) {
		return point;
	}
	const glm::vec3 delta = point - *m_start;
	const glm::vec3 magnitude = glm::abs(delta);
	int axis = 0;
	if (magnitude.y > magnitude[axis]) {
		axis = 1;
	}
	if (magnitude.z > magnitude[axis]) {
		axis = 2;
	}
	glm::vec3 locked = *m_start;
	locked[axis] = point[axis];
	return locked;
}

void Ruler::draw(const editor::CameraView& camera, glm::vec2 viewport, bool tool_active) const {
	if (viewport.x <= 0.0f || viewport.y <= 0.0f) {
		return;
	}
	for (const Segment& segment : m_segments) {
		drawSegment(camera, viewport, segment.a, segment.b, k_color, m_snap_step);
	}
	if (tool_active && m_preview.has_value()) {
		if (m_start.has_value()) {
			drawSegment(camera, viewport, *m_start, *m_preview, k_preview_color, m_snap_step);
		} else {
			drawMarker(camera, viewport, *m_preview, k_preview_color);
		}
	}
}

auto Ruler::snapshot(const editor::CameraView& camera, glm::vec2 viewport, bool tool_active) const -> event::RulerChanged {
	event::RulerChanged out;
	out.snap_step = m_snap_step;
	if (viewport.x <= 0.0f || viewport.y <= 0.0f) {
		return out;
	}
	out.segments.reserve(m_segments.size());
	for (const Segment& segment : m_segments) {
		out.segments.push_back(labelOf(camera, viewport, segment.a, segment.b));
	}
	if (tool_active && m_start.has_value() && m_preview.has_value()) {
		out.has_preview = true;
		out.preview = labelOf(camera, viewport, *m_start, *m_preview);
	}
	return out;
}

// the workspace calls this every tick and only sends RulerChanged when it
// returns false, so orbiting the camera doesn't flood the app with
// sub-pixel label moves
auto Ruler::similar(const event::RulerChanged& a, const event::RulerChanged& b) -> bool {
	const auto same = [](const event::RulerSegment& x, const event::RulerSegment& y) {
		return x.label_visible == y.label_visible && x.a == y.a && x.b == y.b && glm::distance(x.label, y.label) < k_label_epsilon;
	};
	return a.has_preview == b.has_preview && a.snap_step == b.snap_step && a.segments.size() == b.segments.size() &&
	       (!a.has_preview || same(a.preview, b.preview)) && std::ranges::equal(a.segments, b.segments, same);
}

}
