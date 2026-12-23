/**
 * @file fly_camera.hpp
 * @author Xein
 * @date 25 Nov 2026
 *
 * @brief A free-fly debug camera for a running game window, switched by the `renderer.editor_camera` setting
 *
 * @ingroup api_editor_native
 */

#pragma once
#include "camera_view.hpp"
#include "editor_camera.hpp"

#include <memory>
#include <toast/events/listener.hpp>

namespace toast {

/**
 * @brief Flies the viewport camera with raw window input, outside the editor UI
 *
 * It's for a game built with the editor library but running in its own
 * window, where there's no C# app to send `EditorCameraMoveState`. It reads
 * `WindowKey`, `WindowMouseButton` and `WindowMousePosition`, turns them
 * into the same editor camera events the app would send, and lets its own
 * EditorCameraController do the moving. The result goes to the renderer
 * through IViewport::setCameraOverride().
 *
 * Keys: W/S/A/D move, E/Q go up and down, Shift boosts, right mouse held
 * looks around.
 *
 * The editor extension owns one and ticks it while no workspace is open;
 * a workspace has its own camera, so the extension calls stop() instead.
 *
 * @ingroup api_editor_native
 */
class EDITOR_API FlyCamera {
public:
	/// Subscribes to window input, does nothing until the setting is on
	FlyCamera();
	/// Clears the camera override if it was flying
	~FlyCamera();

	FlyCamera(const FlyCamera&) = delete;
	auto operator=(const FlyCamera&) -> FlyCamera& = delete;

	/**
	 * @brief Starts or stops with the setting, then moves and pushes the camera
	 * @param dt  Seconds since last tick
	 */
	void tick(float dt);

	/**
	 * @brief Returns whether it's driving the camera
	 * @return True while `renderer.editor_camera` is on
	 */
	[[nodiscard]]
	auto flying() const -> bool {
		return m_flying;
	}

	/// Hands the camera back to the game and lets go of WASD, does nothing when it isn't flying
	void stop();

private:
	/// Starts at the renderer's current camera so turning it on doesn't jump
	void start();
	/// Sends the held key state as `EditorCameraMoveState`
	void sendMovement() const;

	editor::CameraView m_camera;            ///< What's pushed as the override
	EditorCameraController m_controller;    ///< Does the moving
	event::Listener m_listener;             ///< Window input subscriptions
	bool m_flying = false;                  ///< Driving the camera
	bool m_looking = false;                 ///< Right mouse held
	bool m_have_mouse = false;              ///< A mouse position has arrived, so deltas are valid
	float m_mouse_x = 0.0F;                 ///< Last mouse x
	float m_mouse_y = 0.0F;                 ///< Last mouse y
	bool m_forward = false;                 ///< W held
	bool m_back = false;                    ///< S held
	bool m_left = false;                    ///< A held
	bool m_right = false;                   ///< D held
	bool m_up = false;                      ///< E held
	bool m_down = false;                    ///< Q held
	bool m_boost = false;                   ///< Shift held
};

}
