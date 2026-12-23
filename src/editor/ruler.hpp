/**
 * @file ruler.hpp
 * @author dario
 * @date 30 Oct 2026
 *
 * @brief The viewport ruler: measured segments, the pending start point and how they're drawn
 *
 * @ingroup api_editor_native
 */

#pragma once

#include "camera_view.hpp"
#include "workspace_events.hpp"

#include <glm/glm.hpp>
#include <optional>
#include <vector>

namespace toast {

/**
 * @brief Point-to-point measurements in world space, one set per workspace
 *
 * The first click sets a start point, the second closes a segment. Segments
 * are drawn with debug lines (a five-line bundle so they stay visible on
 * busy voxels, X/Y/Z legs in red, green and blue, and ticks along the
 * length). The length labels are drawn by the C# overlay from the screen
 * positions in snapshot(), sent as `RulerChanged`.
 *
 * Workspace owns input: it picks points on the scene or the z=0 ground
 * plane, snaps them and calls place(). See workspace_ruler.cpp.
 *
 * @ingroup api_editor_native
 */
class Ruler {
public:
	/// Oldest segments are dropped past this many
	static constexpr size_t k_max_segments = 64;

	/**
	 * @brief Starts a segment, or finishes the pending one
	 * @param point  World point, already snapped
	 */
	void place(glm::vec3 point);

	/**
	 * @brief Sets the point under the cursor, drawn as a marker or a live segment
	 * @param point  World point, or empty when nothing is hit
	 */
	void setPreview(std::optional<glm::vec3> point);

	/// Drops the start point and the preview and keeps finished segments, bound to Escape
	void cancelPending();

	/// Drops the start point if there is one, otherwise the newest segment, bound to Backspace and Delete
	void removeLast();

	/// Drops everything
	void clear();

	/**
	 * @brief Sets the base tick spacing
	 * @param step  Meters; comes from IWorkspaceHost::setRulerSnapStep()
	 */
	void setSnapStep(float step) noexcept { m_snap_step = step; }

	/**
	 * @brief Returns the start point of the segment being placed
	 * @return The point, or empty between segments
	 */
	[[nodiscard]]
	auto pending() const noexcept -> std::optional<glm::vec3> {
		return m_start;
	}

	/**
	 * @brief Returns whether there's nothing to draw
	 * @return True with no segments and no start point
	 */
	[[nodiscard]]
	auto empty() const noexcept -> bool {
		return m_segments.empty() && !m_start.has_value();
	}

	/**
	 * @brief Constrains a point to the dominant world axis from the start point (Shift held)
	 * @param point  Candidate end point
	 * @return The start point with only the axis of largest difference moved, or `point` if no start
	 */
	[[nodiscard]]
	auto lockAxis(glm::vec3 point) const -> glm::vec3;

	/**
	 * @brief Draws segments and the preview with debug lines
	 * @param camera       Camera, for pixel-sized markers and ticks
	 * @param viewport     Viewport size in pixels; nothing is drawn if either side is 0
	 * @param tool_active  The ruler tool is selected; the preview only shows then
	 */
	void draw(const editor::CameraView& camera, glm::vec2 viewport, bool tool_active) const;

	/**
	 * @brief Builds the `RulerChanged` event with screen positions for the labels
	 * @param camera       Camera to project with
	 * @param viewport     Viewport size in pixels
	 * @param tool_active  The ruler tool is selected
	 * @return The event, labels more than 64 px off screen are marked hidden
	 */
	[[nodiscard]]
	auto snapshot(const editor::CameraView& camera, glm::vec2 viewport, bool tool_active) const -> event::RulerChanged;

	/**
	 * @brief Decides whether a new snapshot is worth sending
	 * @param a  Last sent
	 * @param b  New
	 * @return True when the points match and every label moved less than 0.25 px
	 */
	[[nodiscard]]
	static auto similar(const event::RulerChanged& a, const event::RulerChanged& b) -> bool;

private:
	/**
	 * @brief A finished measurement
	 * @ingroup api_editor_native
	 */
	struct Segment {
		glm::vec3 a {0.0f};                  ///< Start
		glm::vec3 b {0.0f};                  ///< End
	};

	std::vector<Segment> m_segments;       ///< Finished segments, oldest first
	std::optional<glm::vec3> m_start;      ///< Start of the segment being placed
	std::optional<glm::vec3> m_preview;    ///< Point under the cursor
	float m_snap_step = 0.1f;              ///< Base tick spacing in meters
};

}
