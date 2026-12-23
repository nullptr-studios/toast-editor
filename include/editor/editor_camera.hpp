/**
 * @file editor_camera.hpp
 * @author Dario
 * @date 08 Dec 2026
 *
 * @brief The editor viewport camera: free fly and orbit around the origin, driven by events from the app
 *
 * @ingroup api_editor_native
 */

#pragma once

#include "camera_view.hpp"
#include "editor_params.hpp"
#include "workspace_events.hpp"

#include <toast/events/listener.hpp>

namespace toast {

/**
 * @brief Moves one workspace's editor camera from the app's input events
 *
 * Every editing workspace owns one. Only the active workspace's controller
 * is enabled, so the four input events below reach exactly one camera; a
 * disabled controller returns false and lets the event go on.
 *
 * | Event                   | Effect                                                     |
 * |-------------------------|------------------------------------------------------------|
 * | `EditorCameraFlyMode`   | Right mouse held: mouse look on or off.                    |
 * | `EditorCameraMoveState` | WASD/QE/Shift state, read every tick.                      |
 * | `EditorCameraLook`      | Mouse delta while looking; ignored when looking is off.    |
 * | `EditorCameraGesture`   | Trackpad pan and pinch zoom.                               |
 *
 * There are two modes. Free mode flies the camera; orbit mode keeps it on
 * a sphere around the world origin (not around the selection), with yaw,
 * elevation and radius. Switching between them keeps the camera where it is.
 * Sensitivities and speed limits come from EditorParams (the `editor.camera`
 * settings).
 *
 * Not to be confused with FlyCamera, the runtime-side debug camera behind
 * the `renderer.editor_camera` param.
 *
 * @ingroup api_editor_native
 * @see @ref editor_manual_workspace
 */
class EDITOR_API EditorCameraController {
public:
	/// Subscribes to the camera events; starts disabled, at (0, -10, 10) looking along +Y
	EditorCameraController();

	/**
	 * @brief Applies held movement keys and writes the result into the camera
	 * @param dt      Seconds since last tick
	 * @param target  Camera to write position and rotation into; null does nothing
	 */
	void tick(float dt, editor::CameraView* target);

	/**
	 * @brief Turns input on or off, turning it off releases every held key and stops mouse look
	 * @param enabled  True for the active workspace's camera
	 */
	void setEnabled(bool enabled) noexcept;

	/**
	 * @brief Applies the camera settings from the viewport toolbar (`SetEditorCameraSettings`)
	 * @param mode                 Free or orbit
	 * @param speed                Meters per second, clamped to the min and max speed settings
	 * @param horizontal_movement  W/S stay level instead of following pitch
	 */
	void configure(event::EditorCameraMode mode, float speed, bool horizontal_movement = false);

	/**
	 * @brief Sets the lens the camera writes into its view every tick
	 *
	 * @p ortho_height is applied only when it differs from the one the last
	 * call passed, so a wheel zoom survives the app resending every setting
	 * when something else changes. When the call switches perspective to
	 * orthographic in orbit mode and @p ortho_height hasn't changed, the
	 * height is seeded from the perspective view instead,
	 * `2 * orbit radius * tan(fov / 2)`, so the framing at the orbit center
	 * stays the same. Switching back to perspective in orbit mode sets the
	 * orbit radius from the height the same way. In free mode a switch keeps
	 * the current height and position.
	 *
	 * @param projection    Perspective or orthographic
	 * @param fov           Vertical field of view in degrees, clamped to `camera.min_fov`..`camera.max_fov`
	 * @param near_plane    Near clip distance in meters, at least 0.001
	 * @param far_plane     Far clip distance in meters, at least near_plane + 0.01
	 * @param ortho_height  Meters visible vertically when orthographic, clamped to 0.01..10000
	 */
	void configureLens(editor::Projection projection, float fov, float near_plane, float far_plane, float ortho_height);

	/**
	 * @brief Zooms like a scroll wheel step: moves along the view, or scales the orbit radius in orbit mode
	 *
	 * An orthographic camera scales its height instead, in both modes, and
	 * leaves the position and orbit radius alone.
	 *
	 * @param delta  Pinch or wheel amount, positive moves in; 0 does nothing
	 */
	void zoom(float delta);

	/**
	 * @brief Copies position, angles, speed and mode from another controller
	 * @param other  Source; play-in-editor uses this so the play camera starts where you were
	 */
	void copyViewFrom(const EditorCameraController& other) noexcept;

	/**
	 * @brief Plain-data camera state, saved across a hot reload by the editor extension
	 *
	 * The layout is written byte for byte into the reload stash, so keep it
	 * trivially copyable.
	 *
	 * @ingroup api_editor_native
	 */
	struct View {
		glm::vec3 position {0.0f};       ///< World position
		float yaw = 0.0f;                ///< Radians around +Z
		float pitch = 0.0f;              ///< Radians, free mode
		float orbit_elevation = 0.0f;    ///< Radians above the XY plane, orbit mode
		float orbit_radius = 0.0f;       ///< Distance from the origin, orbit mode
		float speed = 0.0f;              ///< Meters per second
		u8 horizontal_movement = 0;      ///< 1 when W/S stay level
		u8 mode = 0;                     ///< event::EditorCameraMode as a byte
		u8 projection = 0;               ///< editor::Projection as a byte
		float fov = 70.0f;               ///< Vertical field of view in degrees
		float near_plane = 0.01f;        ///< Near clip distance in meters
		float far_plane = 5000.0f;       ///< Far clip distance in meters
		float ortho_height = 10.0f;      ///< Meters visible vertically when orthographic
	};

	/**
	 * @brief Returns the current state
	 * @return A copy
	 */
	[[nodiscard]]
	auto view() const noexcept -> View;

	/**
	 * @brief Restores a saved state
	 * @param view  State from view()
	 */
	void setView(const View& view) noexcept;

	/**
	 * @brief Switches to free mode and puts the camera at a pose (Frame Selected, Align to Camera)
	 * @param position  World position
	 * @param rotation  World rotation; roll is dropped, pitch clamped to about 89 degrees
	 */
	void placeAt(glm::vec3 position, const glm::quat& rotation) noexcept;

	/**
	 * @brief Returns whether the fly camera is being steered
	 * @return True while the right mouse button is held for mouse look
	 */
	[[nodiscard]]
	auto flying() const noexcept -> bool {
		return m_active;
	}

	/**
	 * @brief Returns the mode
	 * @return Free or orbit
	 */
	[[nodiscard]]
	auto mode() const noexcept -> event::EditorCameraMode {
		return m_mode;
	}

	/**
	 * @brief Returns the movement speed
	 * @return Meters per second, before Shift boost
	 */
	[[nodiscard]]
	auto speed() const noexcept -> float {
		return m_speed;
	}

	/**
	 * @brief Returns the camera position
	 * @return World position
	 */
	[[nodiscard]]
	auto position() const noexcept -> glm::vec3 {
		return m_position;
	}

	/**
	 * @brief Returns the orbit radius
	 * @return Distance from the origin
	 */
	[[nodiscard]]
	auto orbitRadius() const noexcept -> float {
		return m_orbit_radius;
	}

	/**
	 * @brief Returns the orbit elevation
	 * @return Radians above the XY plane
	 */
	[[nodiscard]]
	auto orbitElevation() const noexcept -> float {
		return m_orbit_elevation;
	}

private:
	event::Listener m_listener;                                           ///< Holds the four input subscriptions

	bool m_enabled = false;                                               ///< Takes input
	bool m_active = false;                                                ///< Mouse look on (right button held)
	bool m_move_forward = false;                                          ///< W held
	bool m_move_back = false;                                             ///< S held
	bool m_move_left = false;                                             ///< A held
	bool m_move_right = false;                                            ///< D held
	bool m_move_up = false;                                               ///< E held
	bool m_move_down = false;                                             ///< Q held
	bool m_boost = false;                                                 ///< Shift held

	glm::vec3 m_position {0.0f, -10.0f, 10.0f};                           ///< World position
	float m_yaw = 0.0f;                                                   ///< Radians around +Z; 0 looks along +Y
	float m_pitch = 0.0f;                                                 ///< Free-mode pitch in radians
	float m_orbit_elevation = 0.0f;                                       ///< Orbit-mode elevation in radians
	float m_orbit_radius = 0.0f;                                          ///< Orbit-mode distance from the origin

	float m_speed = editorParams().camera_default_speed;                  ///< Meters per second, 5 by default
	bool m_horizontal_movement = false;                                   ///< W/S stay level
	event::EditorCameraMode m_mode = event::EditorCameraMode::free;       ///< Current mode

	editor::Projection m_projection = editor::Projection::perspective;    ///< Perspective or orthographic
	float m_fov = editorParams().camera_default_fov;                      ///< Vertical field of view in degrees
	float m_near_plane = editorParams().camera_default_near;              ///< Near clip distance in meters
	float m_far_plane = editorParams().camera_default_far;                ///< Far clip distance in meters
	float m_ortho_height = editorParams().camera_default_ortho_height;    ///< Meters visible vertically when orthographic
	/// The ortho_height the last configureLens() call passed; a negative value means none yet
	float m_requested_ortho_height = -1.0f;

	/// Pitch and elevation stop short of straight up or down, where yaw would flip
	static constexpr float k_pitch_limit = 1.5533f;    // ~89 degrees

	/**
	 * @brief Changes mode, carrying the view across so the camera doesn't jump
	 * @param mode  New mode
	 */
	void setMode(event::EditorCameraMode mode);

	/// Smallest orthographic height in meters
	static constexpr float k_min_ortho_height = 0.01f;
	/// Largest orthographic height in meters
	static constexpr float k_max_ortho_height = 10000.0f;

	/**
	 * @brief Sets the orthographic height, clamped to the allowed range
	 * @param height  Meters visible vertically
	 */
	void setOrthoHeight(float height) noexcept;

	/**
	 * @brief Copies the lens into a camera view
	 * @param target  View to write projection, fov, planes and ortho height into
	 */
	void writeLens(editor::CameraView& target) const noexcept;

	/// Recomputes orbit radius, yaw and elevation from the current position
	void syncOrbitFromPosition();

	/**
	 * @brief Turns the camera, or orbits it in orbit mode
	 * @param dx  Horizontal mouse delta in pixels
	 * @param dy  Vertical mouse delta in pixels
	 */
	void applyLook(float dx, float dy);

	/**
	 * @brief Slides the camera on its view plane; in orbit mode it orbits instead
	 * @param dx  Horizontal gesture delta
	 * @param dy  Vertical gesture delta
	 */
	void applyPan(float dx, float dy);

	/**
	 * @brief Builds the rotation from yaw and pitch (or elevation in orbit mode)
	 * @return World rotation with no roll
	 */
	[[nodiscard]]
	auto orientation() const -> glm::quat;
};

}
