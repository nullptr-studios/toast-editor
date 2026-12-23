/**
 * @file editor_camera.cpp
 *
 * Axes: Z is up, yaw 0 looks along +Y, positive yaw turns left. Orbit mode
 * places the camera at `(sin(yaw), -cos(yaw)) * r * cos(elevation)` with
 * height `r * sin(elevation)`, always looking at the origin.
 *
 * @ingroup api_editor_native
 */

#include "editor_camera.hpp"

#include "workspace_events.hpp"

namespace toast {

void EditorCameraController::setEnabled(bool enabled) noexcept {
	if (m_enabled == enabled) {
		return;
	}
	m_enabled = enabled;
	if (!m_enabled) {
		// drop held keys so losing focus mid drag does not keep flying
		m_active = false;
		m_move_forward = m_move_back = m_move_left = m_move_right = m_move_up = m_move_down = m_boost = false;
	}
}

EditorCameraController::EditorCameraController() {
	syncOrbitFromPosition();

	m_listener.subscribe<event::EditorCameraFlyMode>([this](const auto& e) {
		if (!m_enabled) {
			return false;
		}
		// only gates looking around, movement follows EditorCameraMoveState on its own
		m_active = e.active;
		return true;
	});

	m_listener.subscribe<event::EditorCameraMoveState>([this](const auto& e) {
		if (!m_enabled) {
			return false;
		}
		m_move_forward = e.forward;
		m_move_back = e.back;
		m_move_left = e.left;
		m_move_right = e.right;
		m_move_up = e.up;
		m_move_down = e.down;
		m_boost = e.boost;
		return true;
	});

	m_listener.subscribe<event::EditorCameraLook>([this](const auto& e) {
		if (!m_enabled) {
			return false;
		}
		if (!m_active) {
			return true;
		}
		applyLook(e.dx, e.dy);
		return true;
	});

	m_listener.subscribe<event::EditorCameraGesture>([this](const auto& e) {
		if (!m_enabled) {
			return false;
		}
		applyPan(e.dx, e.dy);
		zoom(e.zoom);
		return true;
	});
}

auto EditorCameraController::view() const noexcept -> View {
	return {
	  m_position,
	  m_yaw,
	  m_pitch,
	  m_orbit_elevation,
	  m_orbit_radius,
	  m_speed,
	  static_cast<u8>(m_horizontal_movement),
	  static_cast<u8>(m_mode),
	  static_cast<u8>(m_projection),
	  m_fov,
	  m_near_plane,
	  m_far_plane,
	  m_ortho_height
	};
}

void EditorCameraController::setView(const View& v) noexcept {
	m_position = v.position;
	m_yaw = v.yaw;
	m_pitch = v.pitch;
	m_orbit_elevation = v.orbit_elevation;
	m_orbit_radius = v.orbit_radius;
	m_speed = v.speed;
	m_horizontal_movement = v.horizontal_movement != 0;
	m_mode = static_cast<event::EditorCameraMode>(v.mode);
	m_projection = static_cast<editor::Projection>(v.projection);
	m_fov = v.fov;
	m_near_plane = v.near_plane;
	m_far_plane = v.far_plane;
	m_ortho_height = v.ortho_height;
}

void EditorCameraController::copyViewFrom(const EditorCameraController& other) noexcept {
	m_position = other.m_position;
	m_yaw = other.m_yaw;
	m_pitch = other.m_pitch;
	m_orbit_elevation = other.m_orbit_elevation;
	m_orbit_radius = other.m_orbit_radius;
	m_speed = other.m_speed;
	m_horizontal_movement = other.m_horizontal_movement;
	m_mode = other.m_mode;
	m_projection = other.m_projection;
	m_fov = other.m_fov;
	m_near_plane = other.m_near_plane;
	m_far_plane = other.m_far_plane;
	m_ortho_height = other.m_ortho_height;
	m_requested_ortho_height = other.m_requested_ortho_height;
}

void EditorCameraController::placeAt(glm::vec3 position, const glm::quat& rotation) noexcept {
	const glm::vec3 forward = rotation * editor::world_forward;
	m_mode = event::EditorCameraMode::free;
	m_position = position;
	m_yaw = std::atan2(-forward.x, forward.y);
	m_pitch = std::clamp(std::asin(std::clamp(forward.z, -1.0f, 1.0f)), -k_pitch_limit, k_pitch_limit);
}

void EditorCameraController::configure(event::EditorCameraMode mode, float speed, bool horizontal_movement) {
	setMode(mode);
	m_speed = clampedBetween(speed, editorParams().camera_min_speed, editorParams().camera_max_speed);
	m_horizontal_movement = horizontal_movement;
}

void EditorCameraController::configureLens(
    editor::Projection projection, float fov, float near_plane, float far_plane, float ortho_height
) {
	const bool to_ortho = m_projection == editor::Projection::perspective && projection == editor::Projection::orthographic;
	const bool to_perspective = m_projection == editor::Projection::orthographic && projection == editor::Projection::perspective;
	m_projection = projection;
	m_fov = clampedBetween(fov, editorParams().camera_min_fov, editorParams().camera_max_fov);
	m_near_plane = std::max(near_plane, 0.001f);
	// a far plane at or below near would give a degenerate matrix
	m_far_plane = std::max(far_plane, m_near_plane + 0.01f);

	// the app sends every field on every change, and its ortho_height is the
	// View size slider, which doesn't follow wheel zoom. only a value that
	// changed since the last message is a real request; anything else would
	// throw the zoom away whenever an unrelated setting moves
	if (ortho_height != m_requested_ortho_height) {
		m_requested_ortho_height = ortho_height;
		setOrthoHeight(ortho_height);
	} else if (to_ortho && m_mode == event::EditorCameraMode::orbit) {
		// keep the framing: show what the perspective camera showed at the orbit center
		setOrthoHeight(2.0f * m_orbit_radius * std::tan(glm::radians(m_fov) * 0.5f));
	}

	// and back: orthographic zoom leaves the radius alone, so put the camera
	// where the perspective view frames the orbit center the same way
	if (to_perspective && m_mode == event::EditorCameraMode::orbit) {
		m_orbit_radius = clampedBetween(
		    m_ortho_height / (2.0f * std::tan(glm::radians(m_fov) * 0.5f)),
		    editorParams().camera_orbit_min_radius,
		    editorParams().camera_orbit_max_radius
		);
	}
}

void EditorCameraController::setMode(event::EditorCameraMode mode) {
	if (mode == m_mode) {
		return;
	}

	// into orbit: derive yaw/elevation/radius from where we are. out of
	// orbit: the orbit camera looks at the origin, so its pitch is minus
	// the elevation; yaw and position already match
	if (mode == event::EditorCameraMode::orbit) {
		syncOrbitFromPosition();
	} else {
		m_pitch = -m_orbit_elevation;
	}
	m_mode = mode;
}

void EditorCameraController::syncOrbitFromPosition() {
	// at (or clamped up to) the minimum radius the angles are meaningless,
	// so keep the old ones instead of dividing by almost nothing
	m_orbit_radius =
	    clampedBetween(glm::length(m_position), editorParams().camera_orbit_min_radius, editorParams().camera_orbit_max_radius);
	if (m_orbit_radius > editorParams().camera_orbit_min_radius) {
		m_yaw = std::atan2(m_position.x, -m_position.y);
		m_orbit_elevation = std::clamp(std::asin(m_position.z / m_orbit_radius), -k_pitch_limit, k_pitch_limit);
	}
}

auto EditorCameraController::orientation() const -> glm::quat {
	const float pitch = m_mode == event::EditorCameraMode::orbit ? -m_orbit_elevation : m_pitch;
	return glm::angleAxis(m_yaw, editor::world_up) * glm::angleAxis(pitch, glm::vec3(1.0f, 0.0f, 0.0f));
}

void EditorCameraController::applyLook(float dx, float dy) {
	m_yaw -= dx * editorParams().camera_look_sensitivity;
	if (m_mode == event::EditorCameraMode::orbit) {
		m_orbit_elevation =
		    std::clamp(m_orbit_elevation + (dy * editorParams().camera_look_sensitivity), -k_pitch_limit, k_pitch_limit);
	} else {
		m_pitch = std::clamp(m_pitch - (dy * editorParams().camera_look_sensitivity), -k_pitch_limit, k_pitch_limit);
	}
}

void EditorCameraController::applyPan(float dx, float dy) {
	if (m_mode == event::EditorCameraMode::orbit) {
		applyLook(dx, dy);
		return;
	}

	const glm::quat rot = orientation();
	const glm::vec3 right = rot * glm::vec3(1.0f, 0.0f, 0.0f);
	const glm::vec3 up = rot * editor::world_up;
	m_position += ((right * -dx) + (up * dy)) * editorParams().camera_pan_sensitivity * m_speed;
}

void EditorCameraController::zoom(float delta) {
	if (delta == 0.0f) {
		return;
	}
	const float factor = std::exp(-delta * editorParams().camera_zoom_sensitivity);
	if (m_projection == editor::Projection::orthographic) {
		// moving along the view changes nothing in a parallel projection: zoom the visible height instead.
		// in orbit mode the radius stays put too, so zooming never drives the camera into what it orbits
		setOrthoHeight(m_ortho_height * factor);
		return;
	}

	if (m_mode == event::EditorCameraMode::orbit) {
		m_orbit_radius =
		    clampedBetween(m_orbit_radius * factor, editorParams().camera_orbit_min_radius, editorParams().camera_orbit_max_radius);
		return;
	}

	m_position += (orientation() * editor::world_forward) * delta * m_speed * editorParams().camera_zoom_sensitivity;
}

void EditorCameraController::setOrthoHeight(float height) noexcept {
	m_ortho_height = clampedBetween(height, k_min_ortho_height, k_max_ortho_height);
}

void EditorCameraController::tick(float dt, editor::CameraView* target) {
	if (!target) {
		return;
	}

	// orbit mode: keys move on the sphere. W/S change elevation, A/D yaw,
	// both at an angular speed that gives the same surface speed as free
	// mode at this radius. Q/E change the radius (Q away, E closer). the
	// position is then rebuilt from the spherical coordinates
	if (m_mode == event::EditorCameraMode::orbit) {
		const float speed = m_speed * (m_boost ? editorParams().camera_boost : 1.0f);
		const float angular_speed = speed / std::max(m_orbit_radius, editorParams().camera_orbit_min_radius);
		if (m_move_forward) {
			m_orbit_elevation += angular_speed * dt;
		}
		if (m_move_back) {
			m_orbit_elevation -= angular_speed * dt;
		}
		if (m_move_left) {
			m_yaw -= angular_speed * dt;
		}
		if (m_move_right) {
			m_yaw += angular_speed * dt;
		}
		if (m_move_down) {
			m_orbit_radius += speed * dt;
		}
		if (m_move_up) {
			m_orbit_radius -= speed * dt;
		}
		m_orbit_elevation = std::clamp(m_orbit_elevation, -k_pitch_limit, k_pitch_limit);
		m_orbit_radius =
		    clampedBetween(m_orbit_radius, editorParams().camera_orbit_min_radius, editorParams().camera_orbit_max_radius);

		const float horizontal = std::cos(m_orbit_elevation) * m_orbit_radius;
		m_position = {
		  std::sin(m_yaw) * horizontal,
		  -std::cos(m_yaw) * horizontal,
		  std::sin(m_orbit_elevation) * m_orbit_radius,
		};
		target->position = m_position;
		target->rotation = orientation();
		writeLens(*target);
		return;
	}

	// free mode: build a move direction from the held keys in camera space
	// (Q/E always world up/down), normalize so diagonals aren't faster, and
	// step by speed * dt. with horizontal movement W/S use forward flattened
	// onto the ground; looking straight down then gives no W/S movement
	const glm::quat rot = orientation();
	const glm::vec3 forward = rot * editor::world_forward;
	const glm::vec3 right = glm::normalize(glm::cross(forward, editor::world_up));

	glm::vec3 walk = forward;
	if (m_horizontal_movement) {
		walk -= editor::world_up * glm::dot(forward, editor::world_up);
		walk = glm::length(walk) > 0.0001f ? glm::normalize(walk) : glm::vec3(0.0f);
	}

	glm::vec3 move(0.0f);
	if (m_move_forward) {
		move += walk;
	}
	if (m_move_back) {
		move -= walk;
	}
	if (m_move_right) {
		move += right;
	}
	if (m_move_left) {
		move -= right;
	}
	if (m_move_up) {
		move += editor::world_up;
	}
	if (m_move_down) {
		move -= editor::world_up;
	}

	if (glm::length(move) > 0.0001f) {
		move = glm::normalize(move);
		const float speed = m_speed * (m_boost ? editorParams().camera_boost : 1.0f);
		m_position += move * speed * dt;
	}

	target->position = m_position;
	target->rotation = rot;
	writeLens(*target);
}

void EditorCameraController::writeLens(editor::CameraView& target) const noexcept {
	target.projection = m_projection;
	target.fov = m_fov;
	target.near_plane = m_near_plane;
	target.far_plane = m_far_plane;
	target.ortho_height = m_ortho_height;
}

}
