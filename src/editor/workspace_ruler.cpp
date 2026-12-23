/**
 * @file workspace_ruler.cpp
 *
 * @ingroup api_editor_native
 */

#include "viewport.hpp"
#include "workspace.hpp"
#include "workspace_events.hpp"
#include "workspace_host_impl.hpp"

#include <toast/services.hpp>
#include <toast/window/window_events.hpp>

namespace toast {

namespace _detail {

constexpr float k_click_distance = 4.0f;    ///< A press and release closer than this many pixels is a click, not a camera drag
constexpr float k_max_ground_distance = 2000.0f;      ///< Farthest ground-plane hit in meters
constexpr int k_sdl_shift = 0x0003;                   ///< SDL left or right Shift modifier bits
constexpr int k_key_escape = 27;                      ///< SDL Escape keycode
constexpr int k_key_backspace = 8;                    ///< SDL Backspace keycode
constexpr int k_key_delete = 127;                     ///< SDL Delete keycode

constexpr int k_key_left_shift = (1 << 30) | 225;     ///< SDL left Shift keycode
constexpr int k_key_right_shift = (1 << 30) | 229;    ///< SDL right Shift keycode

}

using namespace _detail;

auto Workspace::rulerPoint() -> std::optional<glm::vec3> {
	// prefer the scene surface under the cursor (toast::picking); with nothing there,
	// fall back to the z=0 ground plane, in front of the camera and within
	// 2 km. then snap to the move snap grid and apply the Shift axis lock
	std::optional<glm::vec3> point;
	if (const std::optional<SceneHit> hit = pickSceneHit()) {
		point = hit->position;
	} else if (const std::optional<Ray> ray = mouseRay(m_gizmo_mouse_pos)) {
		if (std::abs(ray->direction.z) > 1e-6f) {
			const float t = -ray->origin.z / ray->direction.z;
			if (t > 0.0f && t < k_max_ground_distance) {
				point = ray->origin + ray->direction * t;
			}
		}
	}
	if (!point.has_value()) {
		return std::nullopt;
	}

	if (m_translate_snap.enabled && m_translate_snap.value > 0.0f) {
		*point = glm::round(*point / m_translate_snap.value) * m_translate_snap.value;
	}
	if (m_ruler_axis_lock) {
		*point = m_ruler.lockAxis(*point);
	}
	return point;
}

auto Workspace::rulerMouseButton(int button, int action, int mods) -> bool {
	if (button != 1) {
		return false;
	}
	m_ruler_axis_lock = (mods & k_sdl_shift) != 0;
	if (action == event::window_input_pressed) {
		m_ruler_press = m_gizmo_mouse_pos;
		return true;
	}
	if (action != event::window_input_released || !m_ruler_press.has_value()) {
		return false;
	}
	const bool click = glm::distance(*m_ruler_press, m_gizmo_mouse_pos) < k_click_distance;
	m_ruler_press.reset();
	if (click) {
		if (const std::optional<glm::vec3> point = rulerPoint()) {
			m_ruler.place(*point);
		}
		m_ruler_hover_dirty = true;
	}
	return true;
}

void Workspace::rulerKey(int key, int action) {
	if (key == k_key_left_shift || key == k_key_right_shift) {
		const bool locked = action != 0;
		if (locked != m_ruler_axis_lock) {
			m_ruler_axis_lock = locked;
			m_ruler_hover_dirty = true;
		}
		return;
	}
	if (m_gizmo_tool != GizmoTool::ruler || action != event::window_input_pressed) {
		return;
	}
	if (key == k_key_escape) {
		if (m_ruler.pending().has_value()) {
			m_ruler.cancelPending();
		} else {
			m_ruler.clear();
		}
	} else if (key == k_key_backspace || key == k_key_delete) {
		m_ruler.removeLast();
	}
	m_ruler_hover_dirty = true;
}

void Workspace::rulerTick() {
	if (!isActiveWorkspace() || m_game_camera) {
		return;
	}
	auto* renderer_viewport = toast::services::get<editor::IViewport>();
	const std::optional<editor::CameraView> camera =
	    renderer_viewport != nullptr ? renderer_viewport->activeCamera() : std::nullopt;
	if (!camera.has_value()) {
		return;
	}
	if (const auto* host = editor::WorkspaceHost::current()) {
		m_ruler.setSnapStep(host->rulerSnapStep());
	}
	const glm::vec2 viewport = renderer_viewport->size();
	const bool tool_active = m_gizmo_tool == GizmoTool::ruler;

	// picking walks the scene, so the preview point is only
	// recomputed when the mouse or camera moved or input marked it dirty
	if (tool_active) {
		const glm::vec3 forward = editor::forward(*camera);
		const bool moved =
		    m_ruler_hover_mouse != m_gizmo_mouse_pos || m_ruler_hover_eye != camera->position || m_ruler_hover_forward != forward;
		if (moved || m_ruler_hover_dirty) {
			m_ruler_hover_mouse = m_gizmo_mouse_pos;
			m_ruler_hover_eye = camera->position;
			m_ruler_hover_forward = forward;
			m_ruler_hover_dirty = false;
			m_ruler.setPreview(rulerPoint());
		}
	}

	// segments draw every frame (debug lines don't persist), the label
	// event only goes out when something moved by a quarter pixel or more
	m_ruler.draw(*camera, viewport, tool_active);

	event::RulerChanged snapshot = m_ruler.snapshot(*camera, viewport, tool_active);
	if (!Ruler::similar(snapshot, m_ruler_sent)) {
		snapshot.workspace_handle = m_handle.data();
		m_ruler_sent = snapshot;
		event::send<event::RulerChanged>(std::move(snapshot));
	}
}

}
