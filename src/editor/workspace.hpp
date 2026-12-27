/**
 * @file workspace.hpp
 * @author Xein
 * @date 15 Jun 2026
 *
 * @brief Workspace: one open scene or prefab tab in the editor, as an engine node owner
 *
 * @ingroup api_editor_native
 * @see @ref editor_manual_workspace
 */

#pragma once

#include "camera_view.hpp"
#include "editor_camera.hpp"
#include "gizmo_builder.hpp"
#include "gizmo_drag.hpp"
#include "gizmo_draw_list.hpp"
#include "gizmo_layout.hpp"
#include "gizmo_nudge.hpp"
#include "ruler.hpp"
#include "workspace_history.hpp"
#include "workspace_host.hpp"

#include <atomic>
#include <functional>
#include <glm/glm.hpp>
#include <glm/gtc/quaternion.hpp>
#include <memory>
#include <toast/debug/gizmo.hpp>
#include <toast/events/listener.hpp>
#include <toast/world/node_owner.hpp>
#include <utility>

namespace editor {
class CaptureScope;
}

namespace toast {

class Node3D;
class WorkspaceAccess;
using Ray = editor::Ray;    ///< Shorthand for editor::Ray

/**
 * @brief One open tab: a node tree the editor edits, plus the viewport state that goes with it
 *
 * A workspace is an INodeOwner, so it owns its nodes the way the engine's
 * world does, and the editor extension registers it with `toast::owners`.
 * Many can be open at once, but only one is active (activeHandle()). The
 * active one is the only one rendered, the only one whose camera moves and
 * the one most editing events act on. Events that name a workspace handle
 * (save, autosave, history, ruler) reach background tabs too.
 *
 * Editing workspaces never run gameplay: they call `init` and `begin` once
 * when built and then only `editor_tick` and extension preview tickers. Press
 * Play and the app asks for a PlayWorkspace, a copy that runs the game.
 * While one exists, editing workspaces stop receiving events.
 *
 * Every change made through the app's events is wrapped in
 * recordHistory(), which turns it into an undo step (see WorkspaceHistory).
 *
 * Extensions don't see this class. They get an editor::IWorkspace through
 * access(), implemented by WorkspaceAccess in workspace_host.cpp.
 *
 * Everything runs on the engine tick thread except nodeEnabledChanged()
 * and findFrom(), which scripts may call from other threads.
 *
 * @ingroup api_editor_native
 * @see @ref editor_manual_workspace
 */
class EDITOR_API Workspace : public INodeOwner {
public:
	/// A size handle dot, ready to draw and pick; see GizmoSizeHandlePoint
	using SizeHandlePoint = GizmoSizeHandlePoint;

	/// At most two dots per axis
	static constexpr size_t k_max_size_handles = k_max_gizmo_size_handles;

	/**
	 * @brief Creates a new, unsaved scene with a single root of the given type
	 * @param type    Reflected node type name for the root
	 * @param handle  Workspace handle from the app
	 */
	Workspace(std::string_view type, UID handle);

	/**
	 * @brief Opens a scene or prefab asset; the workspace handle is the asset's UID
	 * @param uid  Asset UID, on failure the workspace has no root (see isValid())
	 */
	Workspace(UID uid);

	/**
	 * @brief Opens a workspace from a text `.tnode` file other than the asset itself, e.g. an autosave
	 * @param uid         Asset UID, used as the handle
	 * @param source_uri  File to read
	 */
	Workspace(UID uid, std::string_view source_uri);

	/**
	 * @brief Rebuilds a workspace from a snapshot after a hot reload of the editor
	 * @param handle       Handle it had before
	 * @param tree         Snapshot of its tree
	 * @param root_name    Root name to restore; empty keeps the snapshot's
	 * @param source_path  Asset path to restore on the root; empty keeps none
	 */
	Workspace(UID handle, const assets::Prefab& tree, std::string_view root_name, std::string_view source_path);

	/**
	 * @brief Returns the editor camera state, saved across a hot reload
	 * @return The state
	 */
	[[nodiscard]]
	auto cameraView() const noexcept -> EditorCameraController::View {
		return m_editor_camera_controller.view();
	}

	/**
	 * @brief Restores the editor camera state
	 * @param view  State from cameraView()
	 */
	void setCameraView(const EditorCameraController::View& view) {
		m_editor_camera_controller.setView(view);
		m_editor_camera_controller.tick(0.0F, &m_editor_camera);
	}

	/**
	 * @brief Serializes the whole tree as a binary editor snapshot
	 * @return Prefab bytes, or empty with no root
	 */
	[[nodiscard]]
	auto snapshotBytes() -> std::vector<u8>;

	/**
	 * @brief Returns the root's asset path
	 * @return Path, or empty for an unsaved scene
	 */
	[[nodiscard]]
	auto sourcePath() const -> std::string {
		return m_root_node.exists() ? std::string(m_root_node->sourcePrefab().path()) : std::string {};
	}

	/// Lets extension tools cancel and let go, clears the camera override, then runs end/destroy and frees the tree
	~Workspace() override;

	/**
	 * @brief Returns the workspace the user is looking at
	 * @return Its handle, or 0 if none
	 * @threadsafe
	 */
	static auto activeHandle() noexcept -> UID { return UID(s_active_handle.load(std::memory_order_acquire)); }

	/**
	 * @brief Changes the active workspace, the extension calls this on `SetActiveWorkspace`
	 * @param handle  New active handle
	 * @threadsafe
	 */
	static void setActiveHandle(UID handle) noexcept { s_active_handle.store(handle.data(), std::memory_order_release); }

	/**
	 * @brief Returns the tab name
	 * @return Root node name, or empty with no root
	 */
	auto name() -> std::string override;

	/**
	 * @brief Returns this as a Workspace, for code holding an INodeOwner
	 * @return This
	 */
	auto asWorkspace() -> Workspace* { return this; }

	// the workspace as extensions reach it through the host
	/**
	 * @brief Returns the extension-facing view of this workspace, created on first use
	 * @return The IWorkspace; lives as long as the workspace
	 */
	[[nodiscard]]
	auto access() -> editor::IWorkspace&;

	/**
	 * @brief Does nothing; editing workspaces don't schedule ticks, PlayWorkspace overrides it
	 * @param from  Ignored
	 * @param to    Ignored
	 */
	void registerDependency(Node& from, Node& to) override;

	/**
	 * @brief Does nothing
	 * @param from  Ignored
	 * @param to    Ignored
	 */
	void unregisterDependency(Node& from, Node& to) override;

	/**
	 * @brief Queues a node whose enabled state changed; sent to the Hierarchy on the next tick
	 * @param node  The node
	 * @threadsafe
	 */
	void nodeEnabledChanged(Node& node) noexcept override;

	/**
	 * @brief Tells the engine what this owner takes part in
	 * @param use  Rendering, physics, gameplay and so on
	 * @return True only for rendering, and only while active
	 */
	[[nodiscard]]
	auto participatesIn(NodeOwnerParticipation use) const noexcept -> bool override;

	/**
	 * @brief Tells the engine whether nodes here get world events
	 * @return False while any play workspace exists
	 */
	[[nodiscard]]
	auto receivesEvents() const noexcept -> bool override;

	/**
	 * @brief Finds a node by name path, with the same syntax as the World (INodeOwner::parseNodeQuery())
	 *
	 * `world/...` and `root/...` both start at the workspace root; a workspace has no global trees, so `global/...`
	 * finds nothing.
	 *
	 * @param origin  Where a relative path starts
	 * @param query   Name path, for example `Door/Hinge` or `world/UI/HUD`
	 * @return The first match, or empty
	 * @threadsafe
	 */
	auto findFrom(const Node& origin, std::string_view query) -> Box<Node> override;

	/**
	 * @brief Finds a node by UID under `origin`
	 * @param origin  Where to start
	 * @param uid     Node UID
	 * @return The node, or empty
	 * @threadsafe
	 */
	auto findFrom(const Node& origin, const UID& uid) -> Box<Node> override;

	/**
	 * @brief Collects every node matching a name path, with the same rules as World::searchFrom()
	 * @param origin  Where a relative path starts
	 * @param query   Name path; `global/...` finds nothing in a workspace
	 * @return Every match, possibly empty
	 * @threadsafe
	 */
	auto searchFrom(const Node& origin, std::string_view query) -> std::vector<Box<Node>> override;

	/**
	 * @brief Returns whether this is a play-in-editor workspace
	 * @return False here, true in PlayWorkspace
	 */
	[[nodiscard]]
	virtual auto isPlaying() const -> bool {
		return false;
	}

	/**
	 * @brief Tells nodes they're being edited, not played
	 * @return The opposite of isPlaying()
	 */
	auto isEditing() noexcept -> bool override { return !isPlaying(); }

	/**
	 * @brief Tells nodes whether this tree is edited, played or simulated
	 * @return PlayMode::editor here; PlayWorkspace returns the mode it was started in
	 */
	[[nodiscard]]
	auto playMode() const noexcept -> PlayMode override {
		return PlayMode::editor;
	}

	/**
	 * @brief Returns whether the viewport shows the game camera instead of the editor camera
	 * @return True after `SetCameraMode` with `game`
	 */
	[[nodiscard]]
	auto usesGameCamera() const noexcept -> bool {
		return m_game_camera;
	}

	/**
	 * @brief Returns the handle the app knows this workspace by
	 * @return The handle; for an opened asset it's the asset UID
	 */
	[[nodiscard]]
	auto handle() const noexcept -> UID {
		return m_handle;
	}

	/**
	 * @brief Starts this workspace's editor camera where another's is
	 * @param source  Workspace to copy from; play mode passes the edited one
	 */
	void inheritEditorCamera(const Workspace& source);

	/**
	 * @brief Records every prefab instance that depends on a prefab about to be reloaded
	 * @param uid  The prefab being reloaded
	 */
	void preparePrefabReload(UID uid);

	/// Rebuilds the recorded instances from the reloaded prefab, keeping overrides and live node objects where it can
	void finishPrefabReload();

protected:
	/**
	 * @brief Names the prefab this tree belongs to, for nested instance bookkeeping
	 * @return The workspace handle
	 */
	[[nodiscard]]
	auto owningPrefabUid() const -> UID override {
		return m_handle;
	}

	/// Selects the constructor that builds no tree; PlayWorkspace fills it in itself
	struct EmptyTag { };

	/**
	 * @brief Creates a workspace with no root yet
	 * @param handle  Workspace handle
	 */
	Workspace(UID handle, EmptyTag);

	UID m_handle;    ///< Handle the app knows this workspace by
	// source assets must outlive the handles held by the node tree
	std::unique_ptr<assets::Prefab>
	    m_owned_source_prefab;    ///< Prefab kept alive for trees built from memory (autosave, snapshot, play)
	Box<Node> m_root_node;        ///< World root
	UID m_shown_origin {0};    ///< Shown as the root's Prefab when set: a play copy's root comes from its own handle, not an asset
	Box<Node> m_focused_node;                   ///< Selected node: Inspector target and gizmo target
	std::vector<Box<Node>> m_extra_selected;    ///< Rest of a multi-selection; follows gizmo drags and Inspector edits
	event::Listener m_listener;                 ///< All event subscriptions

	                                            // mirrored editor toolbar state; defaults match the editor's
	/**
	 * @brief One snapping toggle and step from the toolbar
	 * @ingroup api_editor_native
	 */
	struct SnapSetting {
		bool enabled = true;                                ///< Snapping on
		float value = 0.0f;                                 ///< Step: meters, degrees or scale factor
	};

	GizmoTool m_gizmo_tool = GizmoTool::select;           ///< Toolbar tool
	bool m_world_space = false;                           ///< Gizmo in world axes instead of the node's
	SnapSetting m_translate_snap {true, 0.10f};           ///< Move snap, 0.1 m
	SnapSetting m_rotate_snap {true, 30.0f};              ///< Rotate snap, 30 degrees
	SnapSetting m_scale_snap {true, 0.10f};               ///< Scale snap, 0.1
	bool m_game_camera = false;                           ///< Viewport looks through the game camera
	editor::CameraView m_editor_camera;                   ///< The pose pushed to IViewport::setCameraOverride()
	EditorCameraController m_editor_camera_controller;    ///< Moves `m_editor_camera`
	std::unique_ptr<WorkspaceHistory> m_history;          ///< Undo support; null until initializeHistory()
	int m_capture_depth = 0;                              ///< Open editor::CaptureScope count
	std::mutex m_enabled_changes_mutex;                   ///< Guards `m_enabled_changes`
	std::vector<Box<Node>> m_enabled_changes;             ///< Nodes queued by nodeEnabledChanged()

	/// Sends queued enabled changes as `HierarchyNodesEnabled`, active workspace only
	void sendEnabledChanges();

	/**
	 * @brief Returns whether this is the active workspace
	 * @return True when the handle matches activeHandle()
	 */
	[[nodiscard]]
	auto isActiveWorkspace() const noexcept -> bool;

	glm::vec2 m_gizmo_mouse_pos {0.0f, 0.0f};                          ///< Last mouse position in viewport pixels
	bool m_mouse_down = false;                                         ///< Left button held
	bool m_extension_gizmo_press = false;                              ///< A toast::gizmo handle took the current press
	GizmoHandle m_gizmo_hover = GizmoHandle::none;                     ///< Handle under the cursor
	GizmoHandle m_gizmo_drag = GizmoHandle::none;                      ///< Handle being dragged
	glm::vec3 m_gizmo_drag_start_world_pos {0.0f};                     ///< World position when the drag began
	glm::quat m_gizmo_drag_start_rotation {1.0f, 0.0f, 0.0f, 0.0f};    ///< World rotation when the drag began
	glm::vec3 m_gizmo_drag_start_scale {1.0f};                         ///< World scale when the drag began
	glm::vec3 m_gizmo_drag_anchor {0.0f};                              ///< Where the cursor first met the drag constraint
	glm::vec3 m_gizmo_drag_axis {0.0f};                                ///< Constraint axis for axis, ring and size drags
	glm::vec3 m_gizmo_drag_plane_normal {0.0f};                        ///< Constraint plane for plane, center and ring drags
	float m_gizmo_drag_start_angle = 0.0f;                             ///< Start angle for rotate and hinge drags
	float m_gizmo_drag_current_factor = 1.0f;                          ///< Live scale factor; the drawn scale line stretches by it
	float m_gizmo_drag_current_angle = 0.0f;          ///< Snapped angle a rotate drag has swept, radians; fills the wedge
	float m_gizmo_drag_swept_angle = 0.0f;            ///< Rotate drag's unsnapped angle so far, radians, unwrapped frame to frame
	float m_gizmo_drag_previous_angle = 0.0f;         ///< Cursor's raw ring angle last frame, radians

	glm::vec3 m_gizmo_drag_start_size {0.0f};         ///< What INodeHandles::begin returned
	glm::vec3 m_gizmo_drag_start_local_pos {0.0f};    ///< Local position when a size drag began
	glm::quat m_gizmo_drag_start_local_rot {1.0f, 0.0f, 0.0f, 0.0f};    ///< Local rotation when a size drag began
	std::optional<std::string> m_gizmo_history_start;    ///< Field value before the drag, set if the drag opened the history step
	gizmo_drag::PrecisionCursor m_gizmo_drag_cursor;     ///< The cursor a drag follows; slower while Shift is held
	glm::vec2 m_gizmo_drag_start_mouse {0.0f};           ///< Where the drag cursor was when the drag began, in viewport pixels
	GizmoHandle m_gizmo_last_handle = GizmoHandle::axis_x;    ///< Last transform handle grabbed; arrow keys nudge along it
	/// The gizmo's draw list, rebuilt by drawGizmo() every frame; kept so its vectors keep their capacity
	mutable editor::GizmoDrawList m_gizmo_draw_list;
	bool m_shift_held = false;    ///< A Shift key is down, from WindowKey and WindowMouseButton
	bool m_ctrl_held = false;     ///< A Ctrl key is down, from WindowKey and WindowMouseButton

	/**
	 * @brief Returns whether a snap setting is in effect right now
	 * @param setting  The toolbar toggle and step
	 * @return The toggle, flipped while Ctrl is held during a drag
	 */
	[[nodiscard]]
	auto gizmoSnapping(const SnapSetting& setting) const -> bool;

	/**
	 * @brief Tracks Shift and Ctrl, and re-applies a drag when either changes
	 * @param shift  A Shift key is down
	 * @param ctrl   A Ctrl key is down
	 */
	void gizmoSetModifiers(bool shift, bool ctrl);

	/**
	 * @brief Returns where the gizmo sits
	 * @return The focused node's world position, or its handle pivot with the volume faces tool
	 */
	[[nodiscard]]
	auto gizmoOrigin() const -> glm::vec3;

	/**
	 * @brief Returns the gizmo's axes as a rotation
	 * @return Identity in world space, else the node's world rotation
	 */
	[[nodiscard]]
	auto gizmoOrientation() const -> glm::quat;

	/**
	 * @brief Returns the size of one gizmo unit in meters, so the gizmo keeps its on-screen size
	 * @return `gizmo.size_px` pixels measured at the gizmo; 0.15 times the camera distance (or the ortho height)
	 *         while the viewport size is unknown; 1 with no camera
	 */
	[[nodiscard]]
	auto gizmoScale() const -> float;

	/**
	 * @brief Asks the focused node's type for its size handle dots
	 * @return Dots in world space and how many there are
	 */
	[[nodiscard]]
	auto collectSizeHandles() const -> std::pair<std::array<SizeHandlePoint, k_max_size_handles>, uint32_t>;

	/**
	 * @brief Hands a size drag step to the node type's INodeHandles::drag
	 * @param delta  Meters along the handle axis, or degrees for a hinge
	 */
	void gizmoApplySizeDrag(float delta);

	/// Updates `m_gizmo_hover` from the mouse; does nothing mid-drag
	void gizmoUpdateHover();

	/**
	 * @brief Starts a drag: records start state, opens a history step and picks the constraint
	 * @param handle  Handle grabbed
	 */
	void gizmoBeginDrag(GizmoHandle handle);

	/// Applies the drag to the focused node, then the same delta to the rest of the selection
	void gizmoUpdateDrag();

	/**
	 * @brief Returns whether the active tool takes arrow-key nudges
	 * @return True for move, rotate and scale
	 */
	[[nodiscard]]
	auto gizmoNudgeTool() const noexcept -> bool;

	/**
	 * @brief Runs an edit on the focused node, then repeats what it did on the rest of the selection
	 * @param primary  The focused node
	 * @param edit     Moves, turns or scales @p primary
	 */
	void gizmoApplyToSelection(Node3D& primary, const std::function<void()>& edit);

	/**
	 * @brief Steps the selection by one snap step along the last handle grabbed
	 *
	 * Follows the nudge table in gizmo_nudge.hpp. Each call is one history
	 * step named "Nudged", and the step is the tool's snap value even with
	 * snapping off. Does nothing without a selection, mid-drag, or with the
	 * select, ruler or volume faces tool.
	 *
	 * @param dx  Right minus left key presses
	 * @param dy  Up minus down key presses
	 */
	void gizmoNudge(int dx, int dy);

	/// Applies the drag to the focused node only
	void gizmoUpdateDragPrimary();

	/// Ends a drag and closes its history step with the final value
	void gizmoEndDrag();

	/// Subscribes to every app event the workspace handles, called by each constructor
	void eventSubscriptions();

	/**
	 * @brief Creates the history
	 * @param available        False for play workspaces
	 * @param initially_saved  The tree matches a file on disk
	 */
	void initializeHistory(bool available, bool initially_saved);

	/**
	 * @brief Replaces the whole tree with a snapshot (undo, redo, reload)
	 * @param snapshot  Snapshot to build
	 * @return False if it couldn't be instantiated; the old tree stays then
	 */
	auto restoreHistorySnapshot(const assets::Prefab& snapshot) -> bool;

	/**
	 * @brief Runs disable/end/destroy on a subtree and frees it, doesn't unlink it from its parent
	 * @param root  Subtree root; reset to empty
	 */
	void destroyOwnedTree(Box<Node>& root);

	/**
	 * @brief Copies a subtree with fresh UIDs and a unique name
	 * @param src           Node to copy
	 * @param par           Parent for the copy
	 * @param after_source  Insert right after `src` instead of at the end
	 * @return The copy, or empty if instantiation failed
	 */
	auto duplicateNode(Box<Node> src, Box<Node> par, bool after_source) -> Box<Node>;

	friend class WorkspaceAccess;
	friend class editor::CaptureScope;
	// shared so the header needs no complete type for the deleter
	std::shared_ptr<WorkspaceAccess> m_access;    ///< Created by access()

	/**
	 * @brief Unlinks a node from its parent without destroying it
	 * @param node  Node
	 */
	void detachNode(Box<Node> node);

	/**
	 * @brief Moves a node under a parent at a child index
	 * @param node    Node
	 * @param parent  New parent
	 * @param index   Child index; past the end appends
	 */
	void reparentNode(Box<Node> node, Box<Node> parent, usize index);

	// the tool that takes mouse moves, null leaves them to the gizmo
	/**
	 * @brief Returns the first extension tool that wants mouse moves
	 * @return The tool, or null
	 */
	[[nodiscard]]
	auto hoveringTool() -> editor::IWorkspaceTool*;

	/**
	 * @brief Returns whether any extension tool is mid-gesture
	 * @return True if one says it's busy
	 */
	[[nodiscard]]
	auto toolBusy() -> bool;

	/**
	 * @brief Offers a mouse button to extension tools in order
	 * @param button   SDL button
	 * @param pressed  Press or release
	 * @param mods     SDL modifiers
	 * @return True once a tool takes it
	 */
	auto toolMouseButton(uint32_t button, bool pressed, int mods) -> bool;

	/**
	 * @brief Returns whether clicking may select nodes
	 * @return False if any extension tool says no
	 */
	[[nodiscard]]
	auto toolsPickNodes() -> bool;

	/**
	 * @brief Picks the node under the mouse, climbing out of prefab internals to the instance
	 * @return The node, or empty
	 */
	auto pickNodeUnderMouse() -> Box<Node>;
	std::optional<glm::vec2> m_pick_press;    ///< Where a possible click-to-select began

	                                          /**
																						 * @brief A scene surface under the mouse
																						 * @ingroup api_editor_native
																						 */
	struct SceneHit {
		Box<Node> node;               ///< Node hit
		float t = 0.0f;               ///< Distance along the ray
		glm::vec3 position {0.0f};    ///< World hit point
	};

	/**
	 * @brief Casts the mouse ray into the scene with `toast::picking`
	 * @return The nearest hit, or empty
	 */
	[[nodiscard]]
	auto pickSceneHit() -> std::optional<SceneHit>;

	/**
	 * @brief Builds a world ray through a viewport pixel
	 * @param mouse  Pixel position
	 * @return The ray, or empty with no camera or a zero-size viewport
	 */
	[[nodiscard]]
	auto mouseRay(const glm::vec2& mouse) const -> std::optional<Ray>;

	/**
	 * @brief Asks the renderer's viewport which camera it drew with
	 * @return The camera, or empty with no viewport
	 */
	[[nodiscard]]
	static auto viewportCamera() -> std::optional<editor::CameraView>;

	/**
	 * @brief Asks the renderer's viewport for its size
	 * @return Pixels, or zero with no viewport
	 */
	[[nodiscard]]
	static auto viewportSize() -> glm::vec2;

	Ruler m_ruler;                             ///< This workspace's measurements
	bool m_ruler_axis_lock = false;            ///< Shift held
	bool m_ruler_hover_dirty = true;           ///< Recompute the preview point next tick
	std::optional<glm::vec2> m_ruler_press;    ///< Where a ruler click began
	glm::vec2 m_ruler_hover_mouse {-1.0f};     ///< Mouse when the preview was computed
	glm::vec3 m_ruler_hover_eye {0.0f};        ///< Camera position then
	glm::vec3 m_ruler_hover_forward {0.0f};    ///< Camera forward then
	event::RulerChanged m_ruler_sent;          ///< Last `RulerChanged` sent

	/**
	 * @brief Returns the snapped point under the mouse for the ruler
	 * @return Scene hit or ground point, or empty
	 */
	[[nodiscard]]
	auto rulerPoint() -> std::optional<glm::vec3>;

	/**
	 * @brief Handles a mouse button while the ruler tool is selected
	 * @param button  SDL button; only 1 (left) is used
	 * @param action  Press or release
	 * @param mods    SDL modifiers; Shift locks the axis
	 * @return True when it used the event
	 */
	auto rulerMouseButton(int button, int action, int mods) -> bool;

	/**
	 * @brief Handles Shift, Escape, Backspace and Delete for the ruler
	 * @param key     SDL keycode
	 * @param action  Press, repeat or release
	 */
	void rulerKey(int key, int action);

	/// Updates the preview, draws the ruler and sends `RulerChanged` if labels moved
	void rulerTick();

	/**
	 * @brief Replaces a node with one of another type, keeping UID, name, children and, optionally, shared fields
	 * @param target       Node to replace; reset to empty
	 * @param type         New type name
	 * @param keep_fields  Copy fields both types have
	 * @return The new node
	 */
	auto retypeNode(Box<Node>& target, std::string_view type, bool keep_fields) -> Box<Node>;

	/**
	 * @brief Saves a subtree as a prefab file and replaces it with an instance of that file
	 * @param target  Subtree root; destroyed
	 * @param path    Asset path to write
	 * @return The new instance, or empty if the path didn't resolve
	 */
	auto promoteNode(Box<Node>& target, std::string_view path) -> Box<Node>;

	/**
	 * @brief Runs a change as one undo step, or as part of the step already open
	 * @tparam F        Callable with no arguments
	 * @param context   Label for the step
	 * @param mutation  The change
	 *
	 * @code
	 * recordHistory(historyContext(event::HistoryOperation::rename, node, "Renamed", old_name, new_name),
	 *               [&] { node->m_name = new_name; });
	 * @endcode
	 */
	template<typename F>
	void recordHistory(WorkspaceHistory::Context context, F&& mutation) {
		const bool owned = m_history && m_history->beginAtomic(std::move(context));
		std::forward<F>(mutation)();
		if (m_history) {
			m_history->finishAtomic(owned);
		}
	}

	/**
	 * @brief Instantiates a prefab as the world root and runs init and begin
	 * @param file  Prefab to build
	 */
	void initFromPrefab(const assets::Handle<assets::Prefab>& file);

	/// Points the viewport at the editor camera, or the game camera, if this is the active workspace
	void applyActiveCamera();

private:
	static inline std::atomic<u64> s_active_handle {0};    ///< Value of activeHandle()

	                                                       /**
																												  * @brief An instance waiting to be rebuilt after a prefab reload
																												  * @ingroup api_editor_native
																												  */
	struct PendingPrefabReload {
		Box<Node> node;                                     ///< Instance root
		assets::Prefab reference;                           ///< Its overrides, as an instance copy
	};

	std::vector<PendingPrefabReload> m_prefab_reloads;    ///< Filled by preparePrefabReload()
	double m_inspector_accum = 0.0;                       ///< Seconds since the Inspector was last sent

public:
	/// The editor tick: previews, camera, tools, transforms, ruler and Inspector
	void tick() override;

	/**
	 * @brief Returns the root
	 * @return The root; check isValid() first
	 */
	[[nodiscard]]
	auto rootNode() const -> const Node& {
		return *m_root_node;
	}

	/**
	 * @brief Sets what the root's Prefab field shows in the Inspector, for a play copy whose root came from its handle
	 * @param origin Scene the copy was made from; zero shows the real value
	 */
	void showOrigin(UID origin) noexcept { m_shown_origin = origin; }

	/**
	 * @brief Returns the root as a box
	 * @return The root, or empty
	 */
	[[nodiscard]]
	auto rootBox() const -> Box<Node> {
		return m_root_node;
	}

	/**
	 * @brief Returns whether the workspace has a tree
	 * @return False if opening or restoring failed
	 */
	[[nodiscard]]
	auto isValid() const -> bool {
		return m_root_node.exists();
	}

	/**
	 * @brief Finds an instance of a prefab, by instance UID first and then by source prefab
	 * @param prefab    Prefab UID
	 * @param instance  Instance root UID, or 0
	 * @return The instance root, or empty
	 */
	[[nodiscard]]
	auto findPrefabInstance(UID prefab, UID instance) -> Box<Node>;

	/// Everything drawGizmo() needs, computed once; see toast::GizmoRenderState
	using GizmoRenderState = toast::GizmoRenderState;

	/**
	 * @brief Computes the gizmo state for drawing
	 * @return Empty (nothing visible) while using the game camera
	 */
	[[nodiscard]]
	auto gizmoRenderState() const -> GizmoRenderState;

	/**
	 * @brief Fills a draw list with this frame's gizmo and size dots
	 * @param out  List to fill; cleared first, left empty when nothing shows (game camera, no node)
	 */
	void buildGizmo(editor::GizmoDrawList& out) const;

	/**
	 * @brief Draws the gizmo; the extension calls it each tick when not playing
	 *
	 * Builds the list with buildGizmo(), then hands it to the viewport with
	 * IViewport::setGizmoDrawList() when the renderer reports
	 * IViewport::supportsGizmoPass(), or draws it with editor::drawGizmoFallback().
	 */
	void drawGizmo() const;

	/**
	 * @brief Lists the render ids of the focused node and its descendants, for the selection outline
	 * @param rids  Cleared and filled
	 */
	void collectOutlinedRids(std::vector<uint64_t>& rids) const;

	/**
	 * @brief Returns the mouse state for extension gizmos (toast::gizmo)
	 * @return Invalid while using the game camera or playing
	 */
	[[nodiscard]]
	auto gizmoPointer() const -> toast::gizmo::Pointer;

	/**
	 * @brief Looks up a node's render id
	 * @param node  Node UID
	 * @return The id, or 0
	 */
	[[nodiscard]]
	auto ridOf(const UID& node) -> uint64_t;

	/**
	 * @brief Returns whether an extension gizmo is under the pointer and wants the press
	 * @return The IGizmos service's answer; false without it
	 */
	[[nodiscard]]
	auto extensionGizmoCaptures() const -> bool;
};
}
