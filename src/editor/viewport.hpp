/**
 * @file viewport.hpp
 * @author Xein
 * @date 15 Dec 2026
 * @api EDITOR_API
 *
 * @brief editor::IViewport, the service a renderer extension provides so the editor can show its picture
 *
 * The editor doesn't render anything. It decides what to draw (which
 * workspace, which camera, what's selected) and moves finished frames from
 * the renderer to the Avalonia window. The renderer extension implements
 * IViewport and registers it with `toast::services::provide`. In a game
 * build nobody provides it, so `services::get<editor::IViewport>()` returns
 * null and every editor call is skipped.
 *
 * @ingroup api_editor_sdk
 * @see @ref editor_extensions_cpp, @ref arch_editor
 */

#pragma once

#include "camera_view.hpp"
#include "gizmo_draw_list.hpp"

#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <toast/types.hpp>
#include <vector>

namespace toast {
class INodeOwner;
class Node;
}

namespace editor {

/**
 * @brief Description of a CPU readback frame copied by IViewport::getFrame()
 *
 * Pixels are 4 bytes each in the renderer's color format, one row every
 * `row_pitch` bytes. The C# side reads this struct by layout, so don't
 * reorder the fields.
 *
 * @ingroup api_editor_sdk
 */
struct ViewportFrame {
	u32 width = 0;        ///< Width in pixels
	u32 height = 0;       ///< Height in pixels
	u32 row_pitch = 0;    ///< Bytes per row, at least `width * 4`
	u64 frame_id = 0;     ///< Increases by one per rendered frame; the app skips ids it has already shown
};

/**
 * @brief The newest frame in the shared-texture ring, filled by IViewport::getSharedFrame()
 *
 * The renderer renders into a ring of `slot_count` GPU images that the
 * Avalonia compositor imports directly, so no pixels go through the CPU.
 * When the ring is rebuilt (resize, device change), `generation` goes up and
 * the app has to export the slots again. Layout is read from C#, so keep the
 * field order.
 *
 * @ingroup api_editor_sdk
 */
struct ViewportSharedFrame {
	u32 width = 0;          ///< Width in pixels
	u32 height = 0;         ///< Height in pixels
	u64 frame_id = 0;       ///< Frame number written into this slot
	u64 generation = 0;     ///< Ring generation; a new value invalidates every exported handle
	u64 memory_size = 0;    ///< Allocation size of one slot's image, needed to import it on the other API
	u32 slot = 0;           ///< Index of the slot holding this frame
	u32 slot_count = 0;     ///< Number of slots in the ring
};

/**
 * @brief OS handles for one shared slot, filled by IViewport::exportSharedSlot()
 *
 * What the values mean is between the renderer and the app's importer. In
 * mafia-voxels, Windows gets one shared D3D11 texture handle in `image`
 * (still owned by the renderer, `ready` and `done` stay 0) and Linux gets
 * three fresh file descriptors that the app owns and closes. Layout is read
 * from C#.
 *
 * @ingroup api_editor_sdk
 */
struct ViewportSharedHandles {
	std::intptr_t image = 0;    ///< Shared image memory handle or fd
	std::intptr_t ready = 0;    ///< Semaphore the renderer signals when the slot's frame is finished, or 0
	std::intptr_t done = 0;     ///< Semaphore the app signals when it has finished reading the slot, or 0
};

/**
 * @brief One entry of the viewport's View mode menu
 *
 * The renderer lists them in IViewport::debugViews(). The editor sends the
 * list to the app as a `ViewportDebugViews` event, and the user's pick comes
 * back as IViewport::setDebugView(id).
 *
 * @ingroup api_editor_sdk
 */
struct DebugView {
	u32 id = 0;             ///< Value passed back to IViewport::setDebugView(); the renderer picks the numbering
	std::string name;       ///< Menu label, e.g. "Albedo"
	std::string group;      ///< Submenu the entry goes in, e.g. "Surface"; entries with the same group sit together
	std::string tooltip;    ///< Hover text; empty for none
};

/**
 * @brief What the editor needs from a renderer to show and drive its viewport
 *
 * Implement this in your renderer extension and provide it while the editor runs:
 *
 * @code
 * #include <editor/viewport.hpp>
 * #include <toast/services.hpp>
 *
 * class MyViewport final : public editor::IViewport {
 *     // ... every pure virtual below ...
 * };
 *
 * // after your renderer exists; mafia-voxels does it where it creates the renderer
 * void MyRenderer::createRenderer() {
 *     if (toast::window::native() == nullptr) {    // no game window: the editor hosts us
 *         m_viewport = std::make_unique<MyViewport>();
 *         toast::services::provide<editor::IViewport>(m_viewport.get());
 *     }
 * }
 *
 * void MyRenderer::unload(toast::ExtensionContext&) {
 *     toast::services::withdraw<editor::IViewport>(m_viewport.get());
 * }
 * @endcode
 *
 * The methods fall in three sets.
 *
 * Scene control (setOwner() through setDebugView()) is called by the editor
 * extension from the engine tick thread, once per frame from
 * `EditorExtension::tick`. setOwner() limits drawing to one workspace's
 * nodes; without it you'd draw every open workspace stacked on top of each
 * other.
 *
 * Frame transport (getFrame() through setWindowState()) is called from the
 * C# app's render and UI threads through the editor DLL's `toast_viewport_*`
 * exports, not from the tick thread. These must be safe to call while the
 * renderer is mid-frame. There are two paths:
 *
 * - Readback: the app calls requestReadback(), then polls getFrame() to copy
 *   the newest frame into its own buffer. Slow but works everywhere.
 * - Shared frame: the app calls enableShared() with its GPU's LUID/UUID. If
 *   that returns true, it polls getSharedFrame(), exports each slot's handles
 *   once per generation with exportSharedSlot(), and brackets every use with
 *   holdSharedSlot() / releaseSharedSlot() so the renderer doesn't write into
 *   a slot that's on screen. If enableShared() returns false the app falls
 *   back to readback.
 *
 * The rest (activeCamera(), size(), secondaryOwner()) are reads the editor
 * uses for picking, gizmos and the ruler.
 *
 * supportsGizmoPass() and setGizmoDrawList() are optional. Leave them alone
 * and the editor draws the transform gizmo as `toast::debug` lines.
 *
 * The destructor is protected: the editor never deletes your viewport.
 *
 * @ingroup api_editor_sdk
 * @see @ref editor_extensions_cpp for a full walkthrough, and
 *      `mafia-voxels/src/renderer/editor_viewport.cpp` for the reference implementation.
 */
class IViewport {
public:
	/// Key the service is registered under in `toast::services`
	static constexpr std::string_view service_name = "editor.viewport";

	/**
	 * @brief Restricts drawing to the nodes of one owner (one workspace)
	 * @param owner  The active workspace, or null when no workspace is open; draw nothing then
	 * @mainthread
	 */
	virtual void setOwner(const toast::INodeOwner* owner) = 0;

	/**
	 * @brief Draws a second owner behind the first, for the Show Others toggle
	 *
	 * When you edit a prefab, Show Others draws the level it sits in around it.
	 * The editor moves that level so the prefab instance lines up with the
	 * prefab you're editing, and hides the instance so it doesn't overlap.
	 *
	 * @param owner      The other workspace, or null to turn it off
	 * @param transform  Applied to every node of `owner` before drawing
	 * @param hidden     A node of `owner` (and its subtree) to skip, or null
	 * @mainthread
	 */
	virtual void setSecondaryOwner(const toast::INodeOwner* owner, const glm::mat4& transform, const toast::Node* hidden) = 0;

	/**
	 * @brief Returns the owner last passed to setSecondaryOwner()
	 * @return The secondary owner, or null; a workspace drawn this way keeps updating its transforms
	 */
	[[nodiscard]]
	virtual auto secondaryOwner() const -> const toast::INodeOwner* = 0;

	/**
	 * @brief Sets the nodes that get a selection outline this frame
	 * @param rids  Runtime ids (`Node::rid()`) of the selection and its children, plus anything outlined through
	 *              `toast::gizmo::IGizmos`; an empty span clears the outline
	 * @mainthread
	 */
	virtual void setOutlined(std::vector<u64> rids) = 0;

	/**
	 * @brief Switches between the editor view and the game's own view
	 * @param game_view  True while a play session runs with the Game camera chosen: draw from the
	 *                   scene camera and skip editor-only overlays
	 * @mainthread
	 */
	virtual void setGameView(bool game_view) = 0;

	/**
	 * @brief Turns drawing of `toast::debug` lines and shapes on or off
	 * @param enabled  The editor always passes true while a viewport exists
	 * @mainthread
	 */
	virtual void setDebugDrawEnabled(bool enabled) = 0;

	/**
	 * @brief Draws from the given camera instead of the scene's camera
	 *
	 * Copy the view; the pointer is only valid during the call. The editor
	 * calls this every frame while its camera moves.
	 *
	 * @param camera  The editor camera, or null to go back to the scene camera
	 * @mainthread
	 */
	virtual void setCameraOverride(const CameraView* camera) = 0;

	/**
	 * @brief Returns the camera the last frame was drawn with
	 * @return The override if set, otherwise the scene camera, or empty when nothing is drawn; the editor builds its
	 *         picking rays from this, so it has to match what's on screen
	 */
	[[nodiscard]]
	virtual auto activeCamera() const -> std::optional<CameraView> = 0;

	/**
	 * @brief Returns the viewport size in pixels
	 * @return Output size, or zero when there's no output yet
	 */
	[[nodiscard]]
	virtual auto size() const -> glm::vec2 = 0;

	/**
	 * @brief Copies the newest readback frame into `dst`
	 * @param dst           Destination buffer owned by the app
	 * @param dst_capacity  Size of `dst` in bytes
	 * @param out           Receives the frame description, may be null; filled even when
	 *                      `dst` is too small, so the app can grow its buffer and retry
	 * @return 1 when a frame was copied, 0 when none is ready, -1 when `dst` is null or too small;
	 *         the editor's export returns 0 when no viewport is provided
	 * @threadsafe
	 */
	virtual auto getFrame(void* dst, u32 dst_capacity, ViewportFrame* out) -> int = 0;

	/**
	 * @brief Asks the renderer to read the next frame back to the CPU for getFrame()
	 * @threadsafe
	 */
	virtual void requestReadback() = 0;

	/**
	 * @brief Resizes the render output to match the viewport control
	 * @param width   New width in pixels
	 * @param height  New height in pixels
	 * @threadsafe
	 */
	virtual void resize(u32 width, u32 height) = 0;

	/**
	 * @brief Switches to the shared-texture path
	 * @param adapter_luid  LUID of the GPU the app composites on (Windows)
	 * @param adapter_uuid  16-byte device UUID of that GPU, may be null
	 * @return True when the renderer runs on the same GPU and could create the ring, false to keep the readback path
	 * @threadsafe
	 */
	virtual auto enableShared(u64 adapter_luid, const u8* adapter_uuid) -> bool = 0;

	/**
	 * @brief Drops the shared ring and goes back to readback
	 * @threadsafe
	 */
	virtual void disableShared() = 0;

	/**
	 * @brief Reports the newest finished frame in the shared ring
	 * @param out  Receives the frame; only written when the return is 1
	 * @return -1 with no shared output at all, 0 when no new frame is ready, 1 with a frame
	 * @threadsafe
	 */
	virtual auto getSharedFrame(ViewportSharedFrame* out) -> int = 0;

	/**
	 * @brief Exports the OS handles of one slot so the app can import it
	 * @param generation  Ring generation from getSharedFrame(); stale generations fail
	 * @param slot        Slot index
	 * @param out         Receives the handles; the app owns them afterwards
	 * @return True on success
	 * @threadsafe
	 */
	virtual auto exportSharedSlot(u64 generation, u32 slot, ViewportSharedHandles* out) -> bool = 0;

	/**
	 * @brief Pins a slot while the app reads or presents it
	 * @param generation  Ring generation
	 * @param slot        Slot index
	 * @param frame_id    Frame the app expects in the slot
	 * @return False if the slot has moved on or the generation is stale; the app then skips the frame
	 * @threadsafe
	 */
	virtual auto holdSharedSlot(u64 generation, u32 slot, u64 frame_id) -> bool = 0;

	/**
	 * @brief Gives a held slot back to the renderer
	 * @param generation  Ring generation
	 * @param slot        Slot index
	 * @param consumed    True if the frame reached the screen, false if it was dropped
	 * @threadsafe
	 */
	virtual void releaseSharedSlot(u64 generation, u32 slot, bool consumed) = 0;

	/**
	 * @brief Tells the renderer whether the editor window is focused or minimized
	 *
	 * The embedded viewport gets no window events of its own, so this is the
	 * only way the renderer learns it can throttle or stop.
	 *
	 * @param focused    The editor window has focus
	 * @param minimized  The editor window is minimized; stop rendering
	 * @threadsafe
	 */
	virtual void setWindowState(bool focused, bool minimized) = 0;

	/**
	 * @brief Lists the view modes for the viewport's View mode menu
	 * @return The entries; empty hides the menu, re-sent whenever the provided viewport changes
	 */
	[[nodiscard]]
	virtual auto debugViews() const -> std::vector<DebugView> = 0;

	/**
	 * @brief Switches the view mode
	 * @param id  A DebugView::id from debugViews(), arrives as the `SetRenderMode` event
	 * @mainthread
	 */
	virtual void setDebugView(u32 id) = 0;

	/**
	 * @brief Tells the editor whether this renderer draws the transform gizmo itself
	 *
	 * Return true once you implement setGizmoDrawList(). The default is false:
	 * the editor then draws the same gizmo through `toast::debug` lines with
	 * depth testing off, which needs nothing from you beyond IDebugDraw.
	 *
	 * @return True to receive the gizmo through setGizmoDrawList()
	 */
	[[nodiscard]]
	virtual auto supportsGizmoPass() const -> bool {
		return false;
	}

	/**
	 * @brief Hands over this frame's transform gizmo, only when supportsGizmoPass() is true
	 *
	 * Copy what you need; the list is only valid during the call. The editor
	 * calls this every frame it shows a workspace, with an empty list when
	 * there's no gizmo to show, and with null while playing or with no
	 * workspace open. Keep drawing the last copy until the next call.
	 *
	 * @param list  The gizmo in world space, or null to draw none
	 * @mainthread
	 */
	virtual void setGizmoDrawList(const GizmoDrawList* list) { (void)list; }

protected:
	/// Not deletable through the interface; the provider owns the object
	~IViewport() = default;
};

}
