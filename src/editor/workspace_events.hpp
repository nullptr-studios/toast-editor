/**
 * @file workspace_events.hpp
 * @author Xein
 * @date 16 Jun 2026
 * @api EDITOR_API
 *
 * @brief The events the editor extension and the C# editor app talk through
 *
 * Every struct here that derives from `Event<T>` has a twin message in
 * `protos/workspace_events.proto` (package `proto.events`, same name) and a
 * `ProtoTraits` specialization in workspace_events.cpp. That's what lets the
 * C# app send and receive them over the engine's proto event bridge. In
 * C++ they're ordinary `event::send` / `Listener::subscribe` events.
 *
 * Each brief below says which way the event goes. "App to engine" ones are
 * mostly handled by toast::Workspace in workspace.cpp; most of them act on
 * the active workspace only. "Engine to app" ones feed panels in the C# app.
 * A few are declared but nothing handles them any more; they say so.
 *
 * Extensions can subscribe to these too: the build copies this header into the
 * editor SDK as `include/editor/workspace_events.hpp`, next to camera_view.hpp,
 * viewport.hpp and workspace_host.hpp.
 *
 * @ingroup api_editor_sdk
 * @see @ref manual_events, @ref arch_editor
 */

#pragma once
#include "viewport.hpp"

#include <cstdint>
#include <glm/glm.hpp>
#include <string>
#include <toast/events/event.hpp>
#include <toast/uid.hpp>
#include <toast/world/node.hpp>
#include <utility>
#include <vector>

namespace event {

/**
 * @brief Asset TOML to preview; declared and bridged, but nothing in the editor handles it
 * @ingroup api_editor_sdk
 */
struct PreviewAssetToml : public Event<PreviewAssetToml> {
	std::string uid;     ///< Asset UID as text
	std::string toml;    ///< TOML source to preview

	                     /**
											  * @brief Builds the event
											  * @param uid   Asset UID as text
											  * @param toml  TOML source
											  */
	PreviewAssetToml(std::string uid, std::string toml) : uid(std::move(uid)), toml(std::move(toml)) { }
};

/**
 * @brief Engine to app: the whole node tree of the active workspace, for the Hierarchy panel
 *
 * Sent by the active workspace in answer to RequestHierarchyUpdate. The whole
 * tree goes every time, so on big scenes this is the heaviest event the
 * editor sends; enable toggles go through HierarchyNodesEnabled instead.
 *
 * @ingroup api_editor_sdk
 */
struct UpdateHierarchyData : Event<UpdateHierarchyData> {
	/**
	 * @brief One node and its children
	 * @ingroup api_editor_sdk
	 */
	struct HierarchyElement {
		toast::UID uid;                            ///< Node UID
		std::string name;                          ///< Node name
		std::string type;                          ///< Reflected type name
		bool enabled;                              ///< Effective enabled state (parent included)
		bool is_prefab;                            ///< Root of a prefab instance (but not the workspace root)
		toast::UID prefab_uid;                     ///< Source prefab when `is_prefab`
		std::vector<std::string> scripts;          ///< URIs of the scripts, in order
		std::vector<HierarchyElement> children;    ///< Children in order, prefab interiors are included too

		/**
		 * @brief Copies a node and, recursively, its whole subtree
		 * @param node  The node; must exist
		 */
		HierarchyElement(const toast::Box<toast::Node>& node);

		/// Empty element, for the proto decoder
		HierarchyElement() = default;
	};

	HierarchyElement root;            ///< The workspace root
	bool is_empty = false;            ///< True when the workspace has no root; `root` is meaningless then
	uint64_t workspace_handle = 0;    ///< Workspace the tree belongs to

	/**
	 * @brief Snapshots a tree
	 * @param node    Root node; an empty box sets `is_empty`
	 * @param handle  Workspace handle
	 */
	UpdateHierarchyData(const toast::Box<toast::Node>& node, uint64_t handle);

	/**
	 * @brief Builds the event from parts, for the proto decoder
	 * @param h         Root element
	 * @param is_empty  No tree
	 * @param handle    Workspace handle
	 */
	UpdateHierarchyData(HierarchyElement h, bool is_empty, uint64_t handle)
	    : root(std::move(h)),
	      is_empty(is_empty),
	      workspace_handle(handle) { }
};

/**
 * @brief Either way: asks the active workspace to send UpdateHierarchyData
 *
 * The editor sends it to itself after every tree edit, and the app sends it
 * when a panel opens. PlayWorkspace also listens to mark its tick schedule dirty.
 *
 * @ingroup api_editor_sdk
 */
struct RequestHierarchyUpdate : Event<RequestHierarchyUpdate> { };

/**
 * @brief Engine to app: enabled flags that changed since last frame, so the Hierarchy can gray rows without a full resend
 * @ingroup api_editor_sdk
 */
struct HierarchyNodesEnabled : Event<HierarchyNodesEnabled> {
	/**
	 * @brief One node's new state
	 * @ingroup api_editor_sdk
	 */
	struct Entry {
		std::vector<toast::UID> path;    ///< UIDs from the root down to the node, so the app can find the row
		bool enabled = false;            ///< Effective enabled state
	};

	std::vector<Entry> nodes;          ///< Changed nodes and all their descendants
	uint64_t workspace_handle = 0;     ///< Workspace they belong to

	/// Empty event, for the proto decoder
	HierarchyNodesEnabled() = default;

	/**
	 * @brief Builds the event
	 * @param nodes   Entries
	 * @param handle  Workspace handle
	 */
	HierarchyNodesEnabled(std::vector<Entry> nodes, uint64_t handle) : nodes(std::move(nodes)), workspace_handle(handle) { }
};

/**
 * @brief Old way to create a node, bridged but unhandled; the app uses WorkspaceCreateNode
 * @ingroup api_editor_sdk
 */
struct WorkspaceCreate : Event<WorkspaceCreate> {
	toast::UID parent;    ///< Parent node
	std::string type;     ///< Node type

	                      /**
												 * @brief Builds the event
												 * @param parent  Parent node
												 * @param type    Node type
												 */
	WorkspaceCreate(toast::UID parent, std::string_view type) : parent(parent), type(type) { }
};

/**
 * @brief App to engine: instance a prefab under a node of the active workspace (drag from the asset browser)
 *
 * One undo step ("Spawn prefab"). The prefab is named either by UID or by URI.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspaceSpawn : Event<WorkspaceSpawn> {
	toast::UID parent;    ///< Node to spawn under
	bool is_uri;          ///< True to use `uri`, false to use `uid`
	toast::UID uid;       ///< Prefab asset UID
	std::string uri;      ///< Prefab asset URI

	/// Empty event, for the proto decoder
	WorkspaceSpawn() = default;

	/**
	 * @brief Spawns by UID
	 * @param parent  Parent node
	 * @param uid     Prefab UID
	 */
	WorkspaceSpawn(toast::UID parent, toast::UID uid) : parent(parent), is_uri(false), uid(uid) { }

	/**
	 * @brief Spawns by URI
	 * @param parent  Parent node
	 * @param uri     Prefab URI
	 */
	WorkspaceSpawn(toast::UID parent, std::string_view uri) : parent(parent), is_uri(true), uri(uri) { }
};

/**
 * @brief Replaced by WorkspaceRemoveNode; kept so old code fails loudly
 * @deprecated Send WorkspaceRemoveNode.
 * @ingroup api_editor_sdk
 */
struct [[deprecated]] WorkspaceRemove : Event<WorkspaceRemove> {
	toast::UID target;    ///< Node to remove

	                      /**
												 * @brief Builds the event
												 * @param target  Node to remove
												 */
	WorkspaceRemove(toast::UID target) : target(target) { }
};

/**
 * @brief App to engine: close a workspace tab (also ends a play session)
 *
 * The editor removes the owner, sends `SceneChanged` and `ClearUnusedAssets`,
 * and clears the active handle if it was this one.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspaceDestroy : Event<WorkspaceDestroy> {
	uint64_t handle;    ///< Workspace handle

	                    /**
											 * @brief Builds the event
											 * @param handle  Workspace handle
											 */
	WorkspaceDestroy(uint64_t handle) : handle(handle) { }
};

/**
 * @brief App to engine: the user switched tabs
 *
 * Only the active workspace renders, receives viewport input and answers
 * most requests. The editor follows with a RequestHierarchyUpdate.
 *
 * @ingroup api_editor_sdk
 */
struct SetActiveWorkspace : Event<SetActiveWorkspace> {
	uint64_t handle;    ///< Workspace handle, 0 for none

	                    /**
											 * @brief Builds the event
											 * @param handle  Workspace handle
											 */
	SetActiveWorkspace(uint64_t handle) : handle(handle) { }
};

/**
 * @brief App to engine: save a workspace (or one subtree of it) to a .tnode file
 *
 * If the file name differs from the node name, the node is renamed first
 * (as an undo step). The open history transaction is committed, the file is
 * written in editor format, and WorkspaceSaveCompleted comes back.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspaceSave : Event<WorkspaceSave> {
	toast::UID target;                ///< Node to save, usually the root
	std::string uri;                  ///< Destination file
	uint64_t workspace_handle = 0;    ///< Workspace, or 0 for the active one
	uint64_t request = 0;             ///< Echoed back in WorkspaceSaveCompleted

	                                  /**
																		 * @brief Builds the event
																		 * @param target            Node to save
																		 * @param uri               Destination file
																		 * @param workspace_handle  Workspace, 0 for the active one
																		 * @param request           Request id to echo
																		 */
	WorkspaceSave(toast::UID target, std::string uri, uint64_t workspace_handle = 0, uint64_t request = 0)
	    : target(target),
	      uri(std::move(uri)),
	      workspace_handle(workspace_handle),
	      request(request) { }
};

/**
 * @brief Engine to app: result of a WorkspaceSave
 * @ingroup api_editor_sdk
 */
struct WorkspaceSaveCompleted : Event<WorkspaceSaveCompleted> {
	uint64_t workspace_handle = 0;    ///< Workspace that saved
	uint64_t request = 0;             ///< Id from the request
	bool success = false;             ///< The file was written
	std::vector<uint8_t> snapshot;    ///< Binary editor snapshot of the saved state; the History panel marks it as the clean point
	std::string error;                ///< What went wrong when `success` is false
};

/**
 * @brief App to engine: write a crash-recovery copy of a workspace
 *
 * Matched by handle, so background tabs autosave too. The interval is the
 * `editor.autosave.interval_seconds` setting (60 s); the app owns the timer.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspaceAutosave : Event<WorkspaceAutosave> {
	uint64_t handle;    ///< Workspace handle
	std::string uri;    ///< Autosave file

	                    /**
											 * @brief Builds the event
											 * @param handle  Workspace handle
											 * @param uri     Autosave file
											 */
	WorkspaceAutosave(uint64_t handle, std::string uri) : handle(handle), uri(std::move(uri)) { }
};

/**
 * @brief App to engine: add a node of a type under a node of the active workspace (the Add Node menu)
 *
 * If the new node has a `createDefaultChildren` callable, it runs too, inside
 * the same undo step.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspaceCreateNode : Event<WorkspaceCreateNode> {
	toast::UID parent;    ///< Parent node
	std::string type;     ///< Reflected type name

	                      /**
												 * @brief Builds the event
												 * @param parent  Parent node
												 * @param type    Reflected type name
												 */
	WorkspaceCreateNode(toast::UID parent, std::string_view type) : parent(parent), type(type) { }
};

/**
 * @brief App to engine: delete a node and its subtree from the active workspace, undoable
 * @ingroup api_editor_sdk
 */
struct WorkspaceRemoveNode : Event<WorkspaceRemoveNode> {
	toast::UID target;    ///< Node to delete; the root can't be deleted

	                      /**
												 * @brief Builds the event
												 * @param target  Node to delete
												 */
	WorkspaceRemoveNode(toast::UID target) : target(target) { }
};

/**
 * @brief App to engine: drag and drop in the Hierarchy, reorders or reparents a node, undoable
 * @ingroup api_editor_sdk
 */
struct WorkspaceMoveNodeTo : Event<WorkspaceMoveNodeTo> {
	toast::UID target;         ///< Node to move; not the root
	toast::UID new_parent;     ///< New parent, or 0 to stay under the current one
	toast::UID predecessor;    ///< Sibling to go after: 0 for first, `UINT64_MAX` for last

	                           /**
														  * @brief Builds the event
														  * @param target       Node to move
														  * @param new_parent   New parent or 0
														  * @param predecessor  Sibling to follow, 0 or `UINT64_MAX`
														  */
	WorkspaceMoveNodeTo(toast::UID target, toast::UID new_parent, toast::UID predecessor)
	    : target(target),
	      new_parent(new_parent),
	      predecessor(predecessor) { }
};

/**
 * @brief App to engine: duplicate a node (Ctrl+D), undoable
 * @ingroup api_editor_sdk
 */
struct WorkspaceDuplicateNode : Event<WorkspaceDuplicateNode> {
	toast::UID source;    ///< Node to copy
	toast::UID parent;    ///< Where the copy goes; it's appended at the end
};

/**
 * @brief App to engine: copy a subtree to the editor's clipboard
 *
 * The clipboard is a static prefab in workspace.cpp shared by all
 * workspaces, so you can copy in one tab and paste in another. It isn't the
 * OS clipboard.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspaceCopyNode : Event<WorkspaceCopyNode> {
	toast::UID source;    ///< Node to copy
};

/**
 * @brief App to engine: paste the clipboard under a node with fresh UIDs, undoable
 * @ingroup api_editor_sdk
 */
struct WorkspacePasteNode : Event<WorkspacePasteNode> {
	toast::UID parent;    ///< Node to paste under
};

/**
 * @brief App to engine: change a node's type (the Change Type menu), undoable, fields aren't kept
 * @ingroup api_editor_sdk
 */
struct NodeChangeType : Event<NodeChangeType> {
	toast::UID node;     ///< Node to change; not the root
	std::string type;    ///< New reflected type name
};

/**
 * @brief App to engine: save a subtree as a new prefab and replace it with an instance (Promote to Prefab)
 *
 * The app creates the empty file and its meta first, so the path already
 * resolves to a UID. The subtree is saved at the origin and the instance
 * keeps the old transform as an override. Undoable.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspacePromoteNode : Event<WorkspacePromoteNode> {
	toast::UID target;    ///< Subtree root; not the workspace root
	std::string path;     ///< Destination asset path
};

/**
 * @brief One measured segment of the ruler, in world space plus where its label goes on screen
 * @ingroup api_editor_sdk
 */
struct RulerSegment {
	glm::vec3 a {0.0f};            ///< Start point
	glm::vec3 b {0.0f};            ///< End point
	glm::vec2 label {0.0f};        ///< Screen position of the segment's midpoint, in viewport pixels
	bool label_visible = false;    ///< The midpoint is on screen (with a 64 px margin) and in front of the camera
};

/**
 * @brief Engine to app: the ruler's segments moved or changed, so the overlay redraws its distance labels
 *
 * The lines themselves are drawn in the engine with debug draw; the app
 * only draws the text. Sent only when something differs from the last one
 * sent (labels within 0.25 px count as the same).
 *
 * @ingroup api_editor_sdk
 */
struct RulerChanged : Event<RulerChanged> {
	uint64_t workspace_handle = 0;         ///< Workspace the ruler belongs to
	std::vector<RulerSegment> segments;    ///< Placed segments, oldest first, at most 64
	RulerSegment preview;                  ///< The segment being placed, from the first click to the cursor
	bool has_preview = false;              ///< `preview` is valid
	float snap_step = 0.1f;                ///< Ruler tick spacing in meters, from IWorkspaceHost::setRulerSnapStep()
};

/**
 * @brief App to engine: the ruler overlay's Clear and Undo buttons
 * @ingroup api_editor_sdk
 */
struct RulerCommand : Event<RulerCommand> {
	uint64_t workspace_handle = 0;    ///< Workspace whose ruler to change
	uint32_t kind = 0;                ///< 0 clears everything, anything else removes the last segment
};

/**
 * @brief Engine to app: the user clicked a node in the viewport (or an extension called IWorkspace::select())
 * @ingroup api_editor_sdk
 */
struct NodePicked : Event<NodePicked> {
	uint64_t workspace_handle = 0;    ///< Workspace clicked in
	toast::UID node;                  ///< Picked node; 0 when the click hit nothing
};

/**
 * @brief App to engine: the Show Others toggle on a prefab tab
 *
 * While on, the level the prefab came from is drawn around it, moved so the
 * instance lines up with the prefab root. See IViewport::setSecondaryOwner().
 * If the level isn't open or doesn't contain the instance, the editor logs
 * one warning and draws nothing extra.
 *
 * @ingroup api_editor_sdk
 */
struct SetShowOthers : Event<SetShowOthers> {
	bool show = false;                ///< Toggle state
	uint64_t workspace = 0;           ///< The prefab workspace the toggle is on
	uint64_t source_workspace = 0;    ///< The level workspace the prefab was opened from
	toast::UID source_instance;       ///< The instance node in that level, 0 to use the first instance of the prefab
};

/**
 * @brief App to engine: the selection changed in the Hierarchy
 *
 * The first node gets the gizmo and the Inspector; the extras move along
 * with gizmo drags and receive the same Inspector edits (except transform
 * and script fields).
 *
 * @ingroup api_editor_sdk
 */
struct SetFocusedNode : Event<SetFocusedNode> {
	toast::UID node;                        ///< Primary selection, 0 for none
	std::vector<toast::UID> extra_nodes;    ///< Other selected nodes

	                                        /**
																					 * @brief Builds the event
																					 * @param n      Primary selection
																					 * @param extra  Other selected nodes
																					 */
	SetFocusedNode(toast::UID n, std::vector<toast::UID> extra = {}) : node(n), extra_nodes(std::move(extra)) { }
};

/**
 * @brief App to engine: an Inspector edit of a reflected field, undoable
 *
 * Values are text in the same format the Inspector receives them in
 * InspectorContent. Quaternions are Euler degrees "x y z", node references
 * are UIDs.
 *
 * @ingroup api_editor_sdk
 */
struct NodeChangeParam : Event<NodeChangeParam> {
	toast::UID node;          ///< Node to edit, 0 for the focused one
	std::string parameter;    ///< Field name
	std::string value;        ///< New value as text

	                          /**
														 * @brief Builds the event
														 * @param node       Node, 0 for the focused one
														 * @param parameter  Field name
														 * @param value      New value as text
														 */
	NodeChangeParam(toast::UID node, std::string_view parameter, std::string_view value)
	    : node(node),
	      parameter(parameter),
	      value(value) { }
};

/**
 * @brief App to engine: rename a node, undoable
 * @ingroup api_editor_sdk
 */
struct NodeChangeName : Event<NodeChangeName> {
	toast::UID node;     ///< Node to rename
	std::string name;    ///< New name

	                     /**
											  * @brief Builds the event
											  * @param n     Node
											  * @param name  New name
											  */
	NodeChangeName(toast::UID n, std::string_view name) : node(n), name(name) { }
};

/**
 * @brief App to engine: an Inspector button was pressed
 *
 * Only reflected methods with the `Button` attribute, no parameters and a
 * void return are called; anything else logs a warning. Undoable.
 *
 * @ingroup api_editor_sdk
 */
struct NodeCallFunction : Event<NodeCallFunction> {
	toast::UID node;         ///< Node, 0 for the focused one
	std::string function;    ///< Method name

	                         /**
													  * @brief Builds the event
													  * @param node  Node, 0 for the focused one
													  * @param f     Method name
													  */
	NodeCallFunction(toast::UID node, std::string_view f) : node(node), function(f) { }
};

/**
 * @brief App to engine: the enabled checkbox of a node, undoable
 * @ingroup api_editor_sdk
 */
struct NodeEnabled : Event<NodeEnabled> {
	toast::UID node;    ///< Node to change
	bool enabled;       ///< New local enabled state

	                    /**
											 * @brief Builds the event
											 * @param n        Node
											 * @param enabled  New state
											 */
	NodeEnabled(toast::UID n, bool enabled) : node(n), enabled(enabled) { }
};

/**
 * @brief App to engine: pause or resume a play session
 * @ingroup api_editor_sdk
 */
struct WorkspacePause : Event<WorkspacePause> {
	uint64_t handle;    ///< Play workspace handle
	bool paused;        ///< True to pause

	                    /**
											 * @brief Builds the event
											 * @param handle  Play workspace handle
											 * @param paused  True to pause
											 */
	WorkspacePause(uint64_t handle, bool paused) : handle(handle), paused(paused) { }
};

/**
 * @brief App to engine: the viewport toolbar's tool buttons
 * @ingroup api_editor_sdk
 */
struct SetGizmoTool : Event<SetGizmoTool> {
	uint32_t tool;    ///< A toast::GizmoTool value: 0 select, 1 move, 2 rotate, 3 scale, 4 ruler, 5 volume faces

	                  /**
										 * @brief Builds the event
										 * @param tool  toast::GizmoTool value
										 */
	SetGizmoTool(uint32_t tool) : tool(tool) { }
};

/**
 * @brief Engine to app: the renderer's view modes, for the viewport's View mode menu
 *
 * Sent when the provided IViewport changes (a renderer loads or unloads)
 * and in answer to RequestViewportDebugViews. Empty without a renderer.
 *
 * @ingroup api_editor_sdk
 */
struct ViewportDebugViews : Event<ViewportDebugViews> {
	std::vector<editor::DebugView> views;    ///< From IViewport::debugViews()
};

/**
 * @brief App to engine: asks for ViewportDebugViews, sent when a viewport is created
 * @ingroup api_editor_sdk
 */
struct RequestViewportDebugViews : Event<RequestViewportDebugViews> { };

/**
 * @brief App to engine: the user picked a view mode; forwarded to IViewport::setDebugView()
 * @ingroup api_editor_sdk
 */
struct SetRenderMode : Event<SetRenderMode> {
	uint32_t mode;    ///< A DebugView::id

	                  /**
										 * @brief Builds the event
										 * @param mode  DebugView::id
										 */
	SetRenderMode(uint32_t mode) : mode(mode) { }
};

/**
 * @brief App to engine: the Local/World toggle; orients the gizmo with the node or with the world axes
 * @ingroup api_editor_sdk
 */
struct SetCoordinateSpace : Event<SetCoordinateSpace> {
	bool world;    ///< True for world axes

	               /**
								  * @brief Builds the event
								  * @param world  True for world axes
								  */
	SetCoordinateSpace(bool world) : world(world) { }
};

/**
 * @brief App to engine: a snapping toggle or step on the viewport toolbar
 *
 * The defaults for a new viewport come from the `editor.snapping.*`
 * settings (move 0.1 m, rotate 30 degrees, scale 0.1, all on).
 *
 * @ingroup api_editor_sdk
 */
struct SetSnapping : Event<SetSnapping> {
	uint32_t kind;    ///< 0 move, 1 rotate, 2 scale
	bool enabled;     ///< Snapping on
	float value;      ///< Step: meters, degrees, or scale factor

	                  /**
										 * @brief Builds the event
										 * @param kind     0 move, 1 rotate, 2 scale
										 * @param enabled  Snapping on
										 * @param value    Step
										 */
	SetSnapping(uint32_t kind, bool enabled, float value) : kind(kind), enabled(enabled), value(value) { }
};

/**
 * @brief App to engine: switch the viewport between the editor camera and the scene's game camera
 *
 * In game camera mode the gizmo, picking, the ruler and extension tool mouse
 * input are all off, and an in-progress drag is dropped.
 *
 * @ingroup api_editor_sdk
 */
struct SetCameraMode : Event<SetCameraMode> {
	bool game;    ///< True for the game camera

	              /**
								 * @brief Builds the event
								 * @param game  True for the game camera
								 */
	SetCameraMode(bool game) : game(game) { }
};

/**
 * @brief App to engine: right mouse held in the viewport; mouse look is on while true
 *
 * Only gates EditorCameraLook. WASD movement follows EditorCameraMoveState
 * whether or not this is on.
 *
 * @ingroup api_editor_sdk
 */
struct EditorCameraFlyMode : Event<EditorCameraFlyMode> {
	bool active;    ///< Mouse look on

	                /**
									 * @brief Builds the event
									 * @param active  Mouse look on
									 */
	EditorCameraFlyMode(bool active) : active(active) { }
};

/**
 * @brief App to engine: grab one frame (the viewport's capture button); handled by the renderer, not the editor
 * @ingroup api_editor_sdk
 */
struct CaptureFrame : Event<CaptureFrame> { };

/**
 * @brief App to engine: which camera movement keys are held right now
 *
 * Sent on every change, as a full state. In orbit mode forward/back change
 * elevation, left/right orbit and up/down change the radius.
 *
 * @ingroup api_editor_sdk
 */
struct EditorCameraMoveState : Event<EditorCameraMoveState> {
	///@{
	/// Held state of W, S, A, D, E, Q and Shift; boost multiplies speed by `editor.camera.boost` (3x).
	bool forward, back, left, right, up, down, boost;
	///@}

	/**
	 * @brief Builds the event
	 * @param forward  W held
	 * @param back     S held
	 * @param left     A held
	 * @param right    D held
	 * @param up       E held
	 * @param down     Q held
	 * @param boost    Shift held
	 */
	EditorCameraMoveState(bool forward, bool back, bool left, bool right, bool up, bool down, bool boost)
	    : forward(forward),
	      back(back),
	      left(left),
	      right(right),
	      up(up),
	      down(down),
	      boost(boost) { }
};

/**
 * @brief App to engine: mouse movement while looking around, in pixels
 *
 * Scaled by `editor.camera.look_sensitivity` (0.0025 rad per pixel).
 * Ignored unless EditorCameraFlyMode is on.
 *
 * @ingroup api_editor_sdk
 */
struct EditorCameraLook : Event<EditorCameraLook> {
	///@{
	/// Horizontal and vertical mouse movement in pixels.
	float dx, dy;
	///@}

	/**
	 * @brief Builds the event
	 * @param dx  Horizontal pixels
	 * @param dy  Vertical pixels
	 */
	EditorCameraLook(float dx, float dy) : dx(dx), dy(dy) { }
};

/**
 * @brief How the editor camera moves
 * @ingroup api_editor_sdk
 */
enum class EditorCameraMode : uint8_t {
	free = 0,    ///< Fly camera: WASD moves, mouse looks
	orbit = 1    ///< Orbits the world origin; look and pan both orbit, zoom changes the radius
};

/**
 * @brief App to engine: the camera settings popup on the viewport toolbar
 * @ingroup api_editor_sdk
 */
struct SetEditorCameraSettings : Event<SetEditorCameraSettings> {
	EditorCameraMode mode;            ///< Free or orbit
	float speed;                      ///< Fly speed in m/s, clamped to `editor.camera.min_speed`..`max_speed`

	uint64_t workspace_handle;        ///< Workspace to configure, 0 for the active one
	bool horizontal_movement;         ///< Keep W/S level instead of flying where the camera points

	editor::Projection projection;    ///< Perspective or orthographic
	float fov;                        ///< Vertical field of view in degrees; 0 uses `editor.camera.default_fov`
	float near_plane;                 ///< Near clip distance in meters; 0 uses `editor.camera.default_near`
	float far_plane;                  ///< Far clip distance in meters; 0 uses `editor.camera.default_far`
	float ortho_height;               ///< Meters visible vertically when orthographic; 0 uses `editor.camera.default_ortho_height`

	                                  /**
																		 * @brief Builds the event
																		 * @param mode                 Free or orbit
																		 * @param speed                Fly speed in m/s
																		 * @param workspace_handle     Workspace, 0 for the active one
																		 * @param horizontal_movement  Keep W/S level
																		 * @param projection           Perspective or orthographic
																		 * @param fov                  Vertical FOV in degrees, 0 for the default
																		 * @param near_plane           Near plane in meters, 0 for the default
																		 * @param far_plane            Far plane in meters, 0 for the default
																		 * @param ortho_height         Orthographic height in meters, 0 for the default
																		 */
	SetEditorCameraSettings(
	    EditorCameraMode mode, float speed, uint64_t workspace_handle = 0, bool horizontal_movement = false,
	    editor::Projection projection = editor::Projection::perspective, float fov = 0.0f, float near_plane = 0.0f,
	    float far_plane = 0.0f, float ortho_height = 0.0f
	)
	    : mode(mode),
	      speed(speed),
	      workspace_handle(workspace_handle),
	      horizontal_movement(horizontal_movement),
	      projection(projection),
	      fov(fov),
	      near_plane(near_plane),
	      far_plane(far_plane),
	      ortho_height(ortho_height) { }

	/**
	 * @brief Builds the event from the proto's integer mode and projection
	 * @param mode                 0 free, 1 orbit
	 * @param speed                Fly speed in m/s
	 * @param workspace_handle     Workspace, 0 for the active one
	 * @param horizontal_movement  Keep W/S level
	 * @param projection           0 perspective, 1 orthographic
	 * @param fov                  Vertical FOV in degrees, 0 for the default
	 * @param near_plane           Near plane in meters, 0 for the default
	 * @param far_plane            Far plane in meters, 0 for the default
	 * @param ortho_height         Orthographic height in meters, 0 for the default
	 */
	SetEditorCameraSettings(
	    uint32_t mode, float speed, uint64_t workspace_handle, bool horizontal_movement, uint32_t projection, float fov,
	    float near_plane, float far_plane, float ortho_height
	)
	    : SetEditorCameraSettings(
	          static_cast<EditorCameraMode>(mode), speed, workspace_handle, horizontal_movement,
	          static_cast<editor::Projection>(projection), fov, near_plane, far_plane, ortho_height
	      ) { }

	/**
	 * @brief Builds the event from the proto's integer mode, with the default lens
	 * @param mode                 0 free, 1 orbit
	 * @param speed                Fly speed in m/s
	 * @param workspace_handle     Workspace, 0 for the active one
	 * @param horizontal_movement  Keep W/S level
	 */
	SetEditorCameraSettings(uint32_t mode, float speed, uint64_t workspace_handle = 0, bool horizontal_movement = false)
	    : SetEditorCameraSettings(static_cast<EditorCameraMode>(mode), speed, workspace_handle, horizontal_movement) { }
};

/**
 * @brief App to engine: trackpad or middle-mouse pan and scroll-wheel zoom
 *
 * Pan is scaled by `editor.camera.pan_sensitivity` and the current speed,
 * zoom by `editor.camera.zoom_sensitivity`. In orbit mode the pan orbits.
 *
 * @ingroup api_editor_sdk
 */
struct EditorCameraGesture : Event<EditorCameraGesture> {
	///@{
	/// Horizontal pan, vertical pan, and zoom (positive moves in).
	float dx, dy, zoom;
	///@}

	/**
	 * @brief Builds the event
	 * @param dx    Horizontal pan
	 * @param dy    Vertical pan
	 * @param zoom  Zoom amount
	 */
	EditorCameraGesture(float dx, float dy, float zoom) : dx(dx), dy(dy), zoom(zoom) { }
};

/**
 * @brief Engine to app: every reflected field of the focused node, for the Inspector
 *
 * Sent by the active workspace at most 12 times a second while a node is
 * selected, whether or not anything changed. Values use the prefab text
 * format, except quaternions (Euler degrees "x y z") and node references
 * (the UID, or empty).
 *
 * @ingroup api_editor_sdk
 */
struct InspectorContent : Event<InspectorContent> {
	/**
	 * @brief One field's current value
	 * @ingroup api_editor_sdk
	 */
	struct InspectorField {
		std::string name;                    ///< Field name
		std::string value;                   ///< Value as text
		std::vector<std::string> options;    ///< Choices for fields with the `Options` attribute, from `Node::inspectorOptions()`

		/**
		 * @brief Builds a field
		 * @param name     Field name
		 * @param value    Value as text
		 * @param options  Dropdown choices, empty for a plain field
		 */
		InspectorField(std::string_view name, std::string_view value, std::vector<std::string> options = {})
		    : name(name),
		      value(value),
		      options(std::move(options)) { }
	};

	std::string uid;                             ///< Node UID as text
	std::string name;                            ///< Node name
	bool enabled;                                ///< Effective enabled state
	std::vector<InspectorField> parameters;      ///< All fields, most derived type first
	std::vector<toast::NodeMessage> messages;    ///< Warnings and errors the node reports, shown above the fields

	                                             /**
																							  * @brief Builds the event
																							  * @param uid       Node UID as text
																							  * @param name      Node name
																							  * @param enabled   Enabled state
																							  * @param fields    Field values
																							  * @param messages  Node messages
																							  */
	InspectorContent(
	    std::string_view uid, std::string_view name, bool enabled, std::vector<InspectorField> fields,
	    std::vector<toast::NodeMessage> messages
	)
	    : uid(uid),
	      name(name),
	      enabled(enabled),
	      parameters(std::move(fields)),
	      messages(std::move(messages)) { }
};

/**
 * @brief Engine to app: the exposed variables of every Lua script on the focused node, one card per script
 *
 * Sent right after InspectorContent at the same 12 Hz.
 *
 * @ingroup api_editor_sdk
 * @see @ref scripting_overview
 */
struct InspectorLuaContent : Event<InspectorLuaContent> {
	/**
	 * @brief One exposed script variable and its editor hints
	 * @ingroup api_editor_sdk
	 */
	struct LuaField {
		std::string path;                         ///< "<script index>:<variable path>", what NodeChangeLuaParam sends back
		std::string name;                         ///< Variable name
		uint32_t kind = 0;                        ///< `scripting::LuaVarKind` value
		bool is_array = false;                    ///< Array of `kind`
		std::string ref_type;                     ///< Node or asset type for reference kinds
		std::string value;                        ///< Current value as text
		std::string default_value;                ///< The script's default, for the reset button
		std::string display_name;                 ///< Label to show instead of `name`, if set
		bool read_only = false;                   ///< Shown but not editable
		bool hidden = false;                      ///< Not shown
		double min = 0.0;                         ///< Slider minimum, when min and max differ
		double max = 0.0;                         ///< Slider maximum
		std::string unit;                         ///< Unit suffix
		std::vector<std::string> enum_options;    ///< Choices for enum variables
		std::string ref_schema;                   ///< For a `Schemas.<name>` data slot: the schema uid the picker filters by
	};

	/**
	 * @brief Nested group inside a LuaGroup
	 * @ingroup api_editor_sdk
	 */
	struct LuaSubgroup {
		std::string name;                ///< Header text
		std::vector<LuaField> fields;    ///< Variables
	};

	/**
	 * @brief Collapsible group of variables in a script card
	 * @ingroup api_editor_sdk
	 */
	struct LuaGroup {
		std::string name;                      ///< Header text
		std::vector<LuaField> fields;          ///< Variables
		std::vector<LuaSubgroup> subgroups;    ///< Nested groups
	};

	/**
	 * @brief Everything one script exposes
	 * @ingroup api_editor_sdk
	 */
	struct LuaScriptCard {
		std::string script;              ///< Script asset path
		std::vector<LuaField> fields;    ///< Ungrouped variables
		std::vector<LuaGroup> groups;    ///< Groups
	};

	std::string uid;                   ///< Node UID as text
	uint32_t schema_version = 0;       ///< Bumps when a script reloads, so the app rebuilds the cards instead of updating values
	std::vector<LuaScriptCard> scripts;    ///< One card per script, in attachment order

	/// Empty event, for the proto decoder
	InspectorLuaContent() = default;

	/**
	 * @brief Builds the event
	 * @param uid             Node UID as text
	 * @param schema_version  Schema version
	 * @param scripts         Cards
	 */
	InspectorLuaContent(std::string_view uid, uint32_t schema_version, std::vector<LuaScriptCard> scripts)
	    : uid(uid),
	      schema_version(schema_version),
	      scripts(std::move(scripts)) { }
};

/**
 * @brief App to engine: an Inspector edit of a Lua script variable, undoable
 * @ingroup api_editor_sdk
 */
struct NodeChangeLuaParam : Event<NodeChangeLuaParam> {
	toast::UID node;      ///< Node, 0 for the focused one
	std::string path;     ///< LuaField::path, "<script index>:<variable path>"
	std::string value;    ///< New value as text

	                      /**
												 * @brief Builds the event
												 * @param node   Node, 0 for the focused one
												 * @param path   Variable path
												 * @param value  New value
												 */
	NodeChangeLuaParam(toast::UID node, std::string_view path, std::string_view value) : node(node), path(path), value(value) { }
};

/**
 * @brief Kind of change a history step records; same values as editor::HistoryOperation and the proto enum
 * @ingroup api_editor_sdk
 */
enum class HistoryOperation : uint8_t {
	initial,          ///< The opened state
	create,           ///< Node added
	remove,           ///< Node deleted
	rename,           ///< Node renamed
	enable,           ///< Node enabled or disabled
	change_value,     ///< Field or script variable changed, gizmo drags included
	move,             ///< Reordered among siblings
	reparent,         ///< Moved to another parent
	retype,           ///< Type changed
	duplicate,        ///< Duplicated
	spawn_prefab,     ///< Prefab instanced
	paste,            ///< Pasted
	promote,          ///< Promoted to prefab
	call_function,    ///< Inspector button
	cherry_pick,      ///< Cherry-picked in the History panel
	merge             ///< Merged in the History panel
};

/**
 * @brief One revision in a history graph; only used by UpdateWorkspaceHistory, which nothing sends
 * @ingroup api_editor_sdk
 */
struct HistoryRevision {
	uint64_t id = 0;                                           ///< Revision id
	uint64_t sequence = 0;                                     ///< Creation order
	std::vector<uint64_t> parents;                             ///< Parent revisions; two for a merge
	toast::UID node_uid;                                       ///< Node the change was about
	std::string node_name;                                     ///< Its name
	HistoryOperation operation = HistoryOperation::initial;    ///< Kind of change
	std::string subject;                                       ///< Label
	std::string previous_value;                                ///< Value before
	std::string current_value;                                 ///< Value after
};

/**
 * @brief Engine to app: the starting snapshot of a workspace's history
 *
 * The History panel's revision graph lives in the C# app; the engine only
 * supplies snapshots. This one is the root revision. Sent in answer to
 * RequestWorkspaceHistory.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspaceHistoryInitialSnapshot : Event<WorkspaceHistoryInitialSnapshot> {
	uint64_t workspace_handle = 0;     ///< Workspace
	std::vector<uint8_t> snapshot;     ///< Binary editor snapshot of the tree; empty when unavailable
	bool available = true;             ///< False for play workspaces
	bool initially_saved = false;      ///< The workspace was opened from a file, so this state is clean
	std::string unavailable_reason;    ///< "History is unavailable during play mode" when not available
};

/**
 * @brief Engine to app: one undo step happened, the app adds it to the graph
 * @ingroup api_editor_sdk
 */
struct WorkspaceHistoryCommitted : Event<WorkspaceHistoryCommitted> {
	uint64_t workspace_handle = 0;                                  ///< Workspace
	std::vector<uint8_t> before_snapshot;                           ///< Tree before the change
	std::vector<uint8_t> after_snapshot;                            ///< Tree after the change
	toast::UID node_uid;                                            ///< Node the change was about
	std::string node_name;                                          ///< Its name
	HistoryOperation operation = HistoryOperation::change_value;    ///< Kind of change
	std::string subject;                                            ///< Label, e.g. "position changed"
	std::string previous_value;                                     ///< Value before, as text
	std::string current_value;                                      ///< Value after, as text
};

/**
 * @brief App to engine: replace the workspace tree with a snapshot; this is how undo, redo and checkout work
 * @ingroup api_editor_sdk
 */
struct WorkspaceApplyHistorySnapshot : Event<WorkspaceApplyHistorySnapshot> {
	uint64_t workspace_handle = 0;    ///< Workspace
	uint64_t request = 0;             ///< Echoed in WorkspaceHistorySnapshotApplied
	std::vector<uint8_t> snapshot;    ///< Binary snapshot to restore
};

/**
 * @brief Engine to app: result of WorkspaceApplyHistorySnapshot
 * @ingroup api_editor_sdk
 */
struct WorkspaceHistorySnapshotApplied : Event<WorkspaceHistorySnapshotApplied> {
	uint64_t workspace_handle = 0;    ///< Workspace
	uint64_t request = 0;             ///< Request id
	bool success = false;             ///< The tree was replaced
	std::string error;                ///< Why not, e.g. "Finish the current inspector edit before navigating history"
};

/**
 * @brief App to engine: three-way merge of snapshots, for cherry-pick and merge in the History panel
 *
 * The engine diffs `incoming` against `base`, applies non-conflicting
 * changes on top of `current`, and either answers with
 * WorkspaceHistoryMergePrepared or, if anything conflicts, with
 * WorkspaceHistoryConflicts first.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspacePrepareHistoryMerge : Event<WorkspacePrepareHistoryMerge> {
	uint64_t workspace_handle = 0;             ///< Workspace
	uint64_t request = 0;                      ///< Request id
	bool is_merge = false;                     ///< Merge (always produce a result) rather than cherry-pick
	std::vector<uint8_t> base_snapshot;        ///< Common ancestor
	std::vector<uint8_t> current_snapshot;     ///< What's in the workspace now
	std::vector<uint8_t> incoming_snapshot;    ///< The revision being brought in
};

/**
 * @brief Engine to app: the merged snapshot, the app then applies it with WorkspaceApplyHistorySnapshot
 * @ingroup api_editor_sdk
 */
struct WorkspaceHistoryMergePrepared : Event<WorkspaceHistoryMergePrepared> {
	uint64_t workspace_handle = 0;    ///< Workspace
	uint64_t request = 0;             ///< Request id
	bool success = false;             ///< `snapshot` is valid
	std::vector<uint8_t> snapshot;    ///< Merged tree
	std::string error;                ///< Why not, e.g. "Merge canceled"
};

/**
 * @brief The full revision graph, declared and bridged, but nothing sends it; the app builds the graph itself
 * @ingroup api_editor_sdk
 */
struct UpdateWorkspaceHistory : Event<UpdateWorkspaceHistory> {
	uint64_t workspace_handle = 0;             ///< Workspace
	bool available = true;                     ///< History works here
	std::string unavailable_reason;            ///< Why not
	uint64_t current_revision = 0;             ///< Checked-out revision
	bool is_dirty = false;                     ///< Differs from the saved revision
	bool transaction_open = false;             ///< An inspector edit is in progress
	std::vector<HistoryRevision> revisions;    ///< All revisions
};

/**
 * @brief App to engine: ask for WorkspaceHistoryInitialSnapshot
 * @ingroup api_editor_sdk
 */
struct RequestWorkspaceHistory : Event<RequestWorkspaceHistory> {
	uint64_t workspace_handle = 0;    ///< Workspace, 0 for the active one
};

/**
 * @brief Bridged but unhandled; the app undoes with WorkspaceApplyHistorySnapshot
 * @ingroup api_editor_sdk
 */
struct WorkspaceUndo : Event<WorkspaceUndo> {
	uint64_t workspace_handle = 0;    ///< Workspace
};

/**
 * @brief Bridged but unhandled; the app redoes with WorkspaceApplyHistorySnapshot
 * @ingroup api_editor_sdk
 */
struct WorkspaceRedo : Event<WorkspaceRedo> {
	uint64_t workspace_handle = 0;    ///< Workspace
};

/**
 * @brief Bridged but unhandled; the app checks out with WorkspaceApplyHistorySnapshot
 * @ingroup api_editor_sdk
 */
struct WorkspaceCheckoutHistory : Event<WorkspaceCheckoutHistory> {
	uint64_t workspace_handle = 0;    ///< Workspace
	uint64_t revision = 0;            ///< Revision id
};

/**
 * @brief Bridged but unhandled; the app cherry-picks with WorkspacePrepareHistoryMerge
 * @ingroup api_editor_sdk
 */
struct WorkspaceCherryPickHistory : Event<WorkspaceCherryPickHistory> {
	uint64_t workspace_handle = 0;    ///< Workspace
	uint64_t revision = 0;            ///< Revision id
};

/**
 * @brief Bridged but unhandled; the app merges with WorkspacePrepareHistoryMerge
 * @ingroup api_editor_sdk
 */
struct WorkspaceMergeHistory : Event<WorkspaceMergeHistory> {
	uint64_t workspace_handle = 0;    ///< Workspace
	uint64_t revision = 0;            ///< Revision id
};

/**
 * @brief App to engine: brackets a long Inspector edit (dragging a number field) into one undo step
 *
 * `begin` snapshots the tree, the NodeChangeParam events in between join the
 * open step, `commit` records it and `cancel` restores the snapshot.
 *
 * @ingroup api_editor_sdk
 */
struct WorkspaceHistoryTransaction : Event<WorkspaceHistoryTransaction> {
	/// Which end of the bracket this is
	enum class Phase : uint8_t {
		begin,                                                        ///< Start the step
		commit,                                                       ///< Record it
		cancel                                                        ///< Throw it away and restore the tree
	};
	uint64_t workspace_handle = 0;                                  ///< Workspace
	uint64_t transaction = 0;                                       ///< Id chosen by the app; commit and cancel must match it
	Phase phase = Phase::begin;                                     ///< Bracket end
	HistoryOperation operation = HistoryOperation::change_value;    ///< Kind of change, for `begin`
	toast::UID node;                                                ///< Node being edited, for `begin`
	std::string subject;                                            ///< Label, for `begin`
};

/**
 * @brief What part of a node two merge sides disagree on
 * @ingroup api_editor_sdk
 */
enum class HistoryConflictKind : uint8_t {
	value,        ///< A reflected field
	name,         ///< The node name
	type,         ///< The node type
	enabled,      ///< `m_local_enabled`
	parent,       ///< `m_parent`
	order,        ///< The order of nodes in the snapshot
	existence,    ///< One side deleted the node, the other changed it (or both created it differently)
	lua_value     ///< A Lua script variable
};

/**
 * @brief One merge conflict, with all three values as text
 * @ingroup api_editor_sdk
 */
struct HistoryConflict {
	uint64_t id = 0;                                          ///< Conflict id, 1-based; answer with it in HistoryConflictResolution
	toast::UID node_uid;                                      ///< Node
	std::string node_name;                                    ///< Its name
	HistoryConflictKind kind = HistoryConflictKind::value;    ///< What disagrees
	std::string field;                                        ///< Field name or Lua path
	uint32_t value_type = 0;                                  ///< `FieldType` of the field, so the dialog can edit a custom value
	bool is_array = false;                                    ///< Field is an array
	std::string ref_type;                                     ///< Reference type, when relevant
	std::string base_value;                                   ///< Ancestor value
	std::string current_value;                                ///< Workspace value
	std::string incoming_value;                               ///< Incoming value
};

/**
 * @brief Engine to app: a merge needs the user to pick values, shows the conflict dialog
 * @ingroup api_editor_sdk
 */
struct WorkspaceHistoryConflicts : Event<WorkspaceHistoryConflicts> {
	uint64_t workspace_handle = 0;             ///< Workspace
	uint64_t request = 0;                      ///< Request id of the merge
	bool is_merge = false;                     ///< Merge or cherry-pick
	uint64_t source_revision = 0;              ///< Always 0; the engine doesn't know revision ids
	std::vector<HistoryConflict> conflicts;    ///< The conflicts
};

/**
 * @brief The user's pick for one conflict
 * @ingroup api_editor_sdk
 */
struct HistoryConflictResolution {
	/// Which value wins
	enum class Choice : uint8_t {
		base,                             ///< The ancestor's
		current,                          ///< Keep the workspace's, the default for conflicts with no resolution
		incoming,                         ///< The incoming revision's
		custom_value                      ///< `custom_value`, parsed with the field's type; unparsable text keeps current
	};
	uint64_t conflict = 0;              ///< HistoryConflict::id
	Choice choice = Choice::current;    ///< The pick
	std::string custom_value;           ///< Text for `custom_value`
};

/**
 * @brief App to engine: the conflict dialog closed, finishes the merge with WorkspaceHistoryMergePrepared
 * @ingroup api_editor_sdk
 */
struct WorkspaceResolveHistoryConflicts : Event<WorkspaceResolveHistoryConflicts> {
	uint64_t workspace_handle = 0;                         ///< Workspace
	uint64_t request = 0;                                  ///< Request id of the merge
	bool cancel = false;                                   ///< The user canceled; answers with "Merge canceled"
	std::vector<HistoryConflictResolution> resolutions;    ///< Picks; missing conflicts keep current
};

}
