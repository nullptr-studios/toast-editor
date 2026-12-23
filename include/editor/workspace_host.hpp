/**
 * @file workspace_host.hpp
 * @author Xein
 * @date 15 Dec 2026
 * @api EDITOR_API
 *
 * @brief editor::IWorkspaceHost and friends: how an extension reaches into the editor's open scenes
 *
 * The editor provides IWorkspaceHost as a service. An extension that wants a
 * viewport tool, edit-time animation previews or a per-frame hook during
 * play-in-editor looks it up, registers what it needs and unregisters on
 * unload. In a game build the service doesn't exist, so the same extension
 * binary still loads: `services::get<editor::IWorkspaceHost>()` is just null.
 *
 * Everything here is header-only. Build against it by adding the editor SDK's
 * `include` folder; there's nothing to link.
 *
 * @ingroup api_editor_sdk
 * @see @ref editor_extensions_cpp, @ref tutorial_editor_tool
 */

#pragma once

#include "camera_view.hpp"

#include <functional>
#include <optional>
#include <string>
#include <string_view>
#include <toast/types.hpp>
#include <toast/uid.hpp>
#include <toast/world/box.hpp>

namespace toast {
class INodeOwner;
class Node;
}

namespace editor {

/**
 * @brief Kind of change an undo step records; picks the icon and wording in the History panel
 *
 * The values match `proto.events.HistoryOperation` and the editor's internal
 * `event::HistoryOperation`, so they're cast straight across. Don't renumber.
 *
 * @ingroup api_editor_sdk
 */
enum class HistoryOperation : u32 {
	initial = 0,           ///< The state the workspace opened in, the editor creates this one
	create = 1,            ///< A node was added
	remove = 2,            ///< A node was deleted
	rename = 3,            ///< A node was renamed
	enable = 4,            ///< A node was enabled or disabled
	change_value = 5,      ///< A field changed; the default, and the right pick for most tools
	move = 6,              ///< A node moved among its siblings
	reparent = 7,          ///< A node moved to another parent
	retype = 8,            ///< A node's type changed
	duplicate = 9,         ///< A node was duplicated
	spawn_prefab = 10,     ///< A prefab was instanced
	paste = 11,            ///< Nodes were pasted
	promote = 12,          ///< A subtree was saved as a new prefab
	call_function = 13,    ///< An inspector button ran
	cherry_pick = 14,      ///< A revision was cherry-picked in the History panel
	merge = 15,            ///< Two revisions were merged in the History panel
};

/**
 * @brief The label of one undo step, passed to IWorkspace::record()
 *
 * Only `operation` and `subject` matter for the undo itself; the rest is
 * shown in the History panel. Leave `node` empty when creating something and
 * the editor fills in the first node that appeared.
 *
 * @ingroup api_editor_sdk
 */
struct HistoryEntry {
	HistoryOperation operation = HistoryOperation::change_value;    ///< What kind of change this is
	toast::UID node;                                                ///< The node it's about; empty to let the editor guess
	std::string node_name;                                          ///< Display name; looked up from `node` when empty
	std::string subject;                                            ///< Short label, e.g. "Volume resized"
	std::string previous_value;                                     ///< Value before, as text, for the panel
	std::string current_value;                                      ///< Value after, as text, for the panel
};

/**
 * @brief One open workspace (a scene or prefab tab) as an extension sees it
 *
 * You get one from IWorkspaceHost::active() or find(), or as the argument of
 * an IWorkspaceTool callback. The reference stays valid until the workspace
 * closes; IWorkspaceTool::closing() tells you when. Don't keep it across
 * frames otherwise; look it up by handle instead.
 *
 * All methods run on the engine tick thread.
 *
 * Tree edits made through here are not undoable on their own. Wrap them in
 * record() so they become one History step:
 *
 * @code
 * auto MyTool::mouseButton(editor::IWorkspace& ws, u32 button, bool pressed, int) -> bool {
 *     if (button != 1 || !pressed) {
 *         return false;
 *     }
 *     toast::Box<toast::Node> parent = ws.focused().exists() ? ws.focused() : ws.root();
 *     ws.record({.operation = editor::HistoryOperation::create, .subject = "Marker added"}, [&] {
 *         ws.createNode(parent, "toast::Node3D");
 *     });
 *     ws.refreshHierarchy();
 *     return true;    // the gizmo and picking don't see this click
 * }
 * @endcode
 *
 * @ingroup api_editor_sdk
 */
class IWorkspace {
public:
	/**
	 * @brief Returns the workspace's handle, the id the editor app uses for the tab
	 * @return Handle; for a workspace opened from an asset it's the asset UID
	 */
	[[nodiscard]]
	virtual auto handle() const -> u64 = 0;

	/**
	 * @brief Returns the node owner behind the workspace
	 * @return The owner; compare it with IViewport::setOwner() arguments or pass it to engine calls
	 */
	[[nodiscard]]
	virtual auto owner() -> toast::INodeOwner& = 0;

	/**
	 * @brief Returns the root node of the scene
	 * @return The root, or an empty box if the workspace failed to load
	 */
	[[nodiscard]]
	virtual auto root() const -> toast::Box<toast::Node> = 0;

	/**
	 * @brief Returns the selected node
	 * @return The primary selection, or an empty box; multi-selection extras aren't exposed
	 */
	[[nodiscard]]
	virtual auto focused() const -> toast::Box<toast::Node> = 0;

	/**
	 * @brief Selects a node and tells the editor app (Hierarchy and Inspector follow)
	 * @param node  The node to select; an empty box clears the selection
	 */
	virtual void select(const toast::Box<toast::Node>& node) = 0;

	/**
	 * @brief Finds a node of this workspace by UID
	 * @param uid  The node's UID
	 * @return The node, or an empty box
	 */
	[[nodiscard]]
	virtual auto find(const toast::UID& uid) -> toast::Box<toast::Node> = 0;

	/**
	 * @brief Returns the last mouse position over the viewport
	 * @return Position in viewport pixels from the top-left corner
	 */
	[[nodiscard]]
	virtual auto mouse() const -> glm::vec2 = 0;

	/**
	 * @brief Builds a world-space ray through a viewport pixel
	 * @param mouse  Pixel position, usually mouse()
	 * @return The ray, or empty when no renderer provides a viewport or it has no size yet
	 */
	[[nodiscard]]
	virtual auto mouseRay(glm::vec2 mouse) const -> std::optional<Ray> = 0;

	/**
	 * @brief Returns the move snapping step from the viewport toolbar
	 * @return Step in meters, or zero when move snapping is off
	 */
	[[nodiscard]]
	virtual auto translateSnap() const -> float = 0;

	/**
	 * @brief Runs a change as one undo step
	 *
	 * The editor snapshots the tree, runs `mutation`, snapshots again and
	 * sends both to the app's History panel. If nothing changed, no step is
	 * recorded. Calls nest: a record() inside another one joins the outer step.
	 * In a play workspace history is off and `mutation` just runs.
	 *
	 * @param entry     Label for the step
	 * @param mutation  The edit; runs synchronously inside the call
	 */
	virtual void record(HistoryEntry entry, const std::function<void()>& mutation) = 0;

	/**
	 * @brief Creates a node of a registered type under `parent`, initialized and enabled
	 * @param parent  Parent node in this workspace
	 * @param type    Reflected type name, e.g. "toast::Node3D"
	 * @return The new node, or an empty box if `parent` is empty or the type is unknown
	 */
	virtual auto createNode(const toast::Box<toast::Node>& parent, std::string_view type) -> toast::Box<toast::Node> = 0;

	/**
	 * @brief Allocates a node that belongs to the workspace but sits in no tree
	 *
	 * Use it for previews and ghosts that you draw or place yourself. It isn't
	 * saved and doesn't show in the Hierarchy. Free it with destroyTree().
	 *
	 * @param type  Reflected type name
	 * @return The node, not yet initialized
	 */
	virtual auto allocateNode(std::string_view type) -> toast::Box<toast::Node> = 0;

	/**
	 * @brief Deep-copies a node with fresh UIDs and a unique name
	 * @param source        Node to copy
	 * @param parent        Where the copy goes
	 * @param after_source  Insert right after `source` instead of at the end of `parent`'s children
	 * @return The copy, or an empty box if instancing failed
	 */
	virtual auto duplicateNode(const toast::Box<toast::Node>& source, const toast::Box<toast::Node>& parent, bool after_source)
	    -> toast::Box<toast::Node> = 0;

	/**
	 * @brief Replaces a node with one of another type in the same place
	 *
	 * The UID, name, children and scripts move over. The old node is destroyed
	 * and `target` is reset.
	 *
	 * @param target       The node to replace; empty afterwards
	 * @param type         New reflected type name
	 * @param keep_fields  Copy fields whose name and type match across
	 * @return The new node
	 */
	virtual auto retypeNode(toast::Box<toast::Node>& target, std::string_view type, bool keep_fields)
	    -> toast::Box<toast::Node> = 0;

	/**
	 * @brief Saves a subtree as a prefab file and replaces it with an instance of it
	 * @param target  Subtree root; destroyed and reset
	 * @param path    Asset path to write; it has to resolve to a UID through the asset manifest, so the editor app
	 *                creates the file and its meta first
	 * @return The new instance, or an empty box if the path didn't resolve to a UID
	 */
	virtual auto promoteNode(toast::Box<toast::Node>& target, std::string_view path) -> toast::Box<toast::Node> = 0;

	/**
	 * @brief Moves a node under another parent at a given index
	 * @param node    Node to move
	 * @param parent  New parent
	 * @param index   Child index; clamped to the end
	 */
	virtual void reparent(const toast::Box<toast::Node>& node, const toast::Box<toast::Node>& parent, usize index) = 0;

	/**
	 * @brief Takes a node out of its parent's children without destroying it
	 * @param node  The node; it keeps its own children
	 */
	virtual void detach(const toast::Box<toast::Node>& node) = 0;

	/**
	 * @brief Runs disable/end/destroy on a subtree and frees it
	 *
	 * It doesn't remove the node from its parent, so call detach() first for
	 * a node that's in the tree. Nodes from allocateNode() can go straight in.
	 *
	 * @param root  Subtree root; reset to empty
	 */
	virtual void destroyTree(toast::Box<toast::Node>& root) = 0;

	/**
	 * @brief Returns `base`, or `base` with a number added, so no child of `parent` has that name yet
	 * @param parent  The parent the name has to be unique under
	 * @param base    Wanted name
	 * @return A free name
	 */
	[[nodiscard]]
	virtual auto uniqueChildName(const toast::Node& parent, std::string_view base) const -> std::string = 0;

	/// Sends the tree to the Hierarchy panel again; call it after you add, remove or rename nodes
	virtual void refreshHierarchy() = 0;

protected:
	/// Not deletable through the interface; the editor owns workspaces
	~IWorkspace() = default;
};

/**
 * @brief A viewport tool from an extension, fed with input before the transform gizmo sees it
 *
 * Register an instance with IWorkspaceHost::registerTool(). One tool object
 * serves every workspace, so keep per-workspace state in a map keyed by
 * IWorkspace::handle(). Every callback runs on the engine tick thread and
 * only for the active workspace, except cancel() and closing(), which run
 * for whichever workspace is closing.
 *
 * Mouse input flows like this when the user clicks in the viewport:
 *
 * 1. If the Ruler tool is selected in the toolbar, it takes the left button first.
 * 2. If any tool is busy(), or no gizmo handle is under the cursor, each
 *    tool's mouseButton() runs in registration order until one returns true.
 * 3. Otherwise a `toast::gizmo::IGizmos` extension gizmo, then the transform
 *    gizmo, then click-to-select get the left button. Picking is skipped if
 *    any tool's picksNodes() is false.
 *
 * Mouse moves go to the first tool whose hovering() is true; if none is, the
 * gizmo updates its hover and drag. Mouse input is ignored entirely while the
 * viewport shows the game camera. key() goes to every tool, always.
 *
 * The first argument of every callback is the workspace the event is for.
 * The default implementations do nothing, so override only what you need.
 * The destructor is protected; you own the tool and must unregister it
 * before destroying it.
 *
 * @ingroup api_editor_sdk
 * @see `mafia-voxels/src/voxel/editor/voxel_tool.hpp` for a full tool.
 */
class IWorkspaceTool {
public:
	/**
	 * @brief Claims mouse moves for this tool instead of the gizmo hover
	 * @return True to get mouseMove() and keep the gizmo from highlighting handles
	 */
	[[nodiscard]]
	virtual auto hovering(IWorkspace& /*workspace*/) -> bool {
		return false;
	}

	/**
	 * @brief Says the tool is mid-gesture
	 * @return True so presses reach mouseButton() even with a gizmo handle under the cursor
	 */
	[[nodiscard]]
	virtual auto busy(IWorkspace& /*workspace*/) -> bool {
		return false;
	}

	/**
	 * @brief Called on every mouse move while hovering() returns true; read the position from IWorkspace::mouse()
	 */
	virtual void mouseMove(IWorkspace& /*workspace*/) { }

	/**
	 * @brief Called on a mouse press or release in the viewport
	 *
	 * The arguments after the workspace are the SDL button number (1 left,
	 * 2 middle, 3 right), true on press and false on release, and the SDL key
	 * modifier mask (`mods & 0x0003` is Shift).
	 *
	 * @return True to consume the event so the gizmo and picking don't see it
	 */
	virtual auto mouseButton(IWorkspace& /*workspace*/, u32 /*button*/, bool /*pressed*/, int /*mods*/) -> bool { return false; }

	/**
	 * @brief Called on every key event while the workspace is active, can't consume it
	 *
	 * The key is an SDL keycode (27 is Escape), and the action is
	 * `event::window_input_pressed` (1), `window_input_released` (0) or
	 * `window_input_repeated` (2).
	 */
	virtual void key(IWorkspace& /*workspace*/, int /*key*/, int /*action*/) { }

	/**
	 * @brief Drops any gesture in progress, called right before closing()
	 */
	virtual void cancel(IWorkspace& /*workspace*/) { }

	/**
	 * @brief Called once per frame for the active workspace, after the editor camera moves; draw overlays here
	 */
	virtual void tick(IWorkspace& /*workspace*/) { }

	/**
	 * @brief Says whether a click may select the node under the cursor
	 * @return False to turn click-to-select off, e.g. while a paint tool is chosen
	 */
	[[nodiscard]]
	virtual auto picksNodes(IWorkspace& /*workspace*/) -> bool {
		return true;
	}

	/**
	 * @brief The workspace is about to be destroyed; free anything you hold of it
	 *
	 * It's still alive during the call, so destroyTree() on your preview nodes
	 * works. Any workspace closing calls this, including play sessions ending.
	 */
	virtual void closing(IWorkspace& /*workspace*/) { }

protected:
	/// Not deletable through the interface; the extension owns the tool
	~IWorkspaceTool() = default;
};

/**
 * @brief Edit-time tick for nodes that should animate without pressing Play
 *
 * Called once per node, every frame, for the active workspace (and for a
 * level drawn behind it by Show Others). Return true if you ticked the node;
 * the remaining tickers are skipped for it. Children are visited either way.
 */
using PreviewTicker = std::function<bool(toast::Node&)>;

/// Runs every play-in-editor frame between `early_tick` and `tick`, while the session isn't paused
using PlayHook = std::function<void()>;

/**
 * @brief The editor's service for extensions: workspaces, tools, previews, play hooks
 *
 * Look it up through `toast::services`. The editor provides it in its
 * extension `init` and withdraws it on unload, so it can appear after your
 * extension loads (load order) and disappear and come back (hot reload). Check
 * it every frame and compare instance() to know when to register again:
 *
 * @code
 * void MyExtension::earlyTick(toast::ExtensionContext&) {
 *     auto* host = toast::services::get<editor::IWorkspaceHost>();
 *     if (host == m_host && (host == nullptr || host->instance() == m_instance)) {
 *         return;    // nothing changed
 *     }
 *     m_ids.clear();    // a new host means the old registrations died with the old one
 *     m_host = host;
 *     if (host == nullptr) {
 *         return;
 *     }
 *     m_instance = host->instance();
 *     host->registerTool(&m_tool);
 *     m_ids.push_back(host->registerPreviewTicker([](toast::Node& node) {
 *         if (auto* spinner = reflect_cast<Spinner>(&node)) {
 *             spinner->tick();
 *             return true;
 *         }
 *         return false;
 *     }));
 *     m_ids.push_back(host->registerPlayHook([] { MyWorld::flushQueued(); }));
 *     host->setRulerSnapStep(0.25f);
 * }
 *
 * void MyExtension::unload(toast::ExtensionContext&) {
 *     if (auto* host = toast::services::get<editor::IWorkspaceHost>(); host == m_host && host != nullptr) {
 *         host->unregisterTool(&m_tool);
 *         for (u64 id : m_ids) {
 *             host->unregister(id);
 *         }
 *     }
 * }
 * @endcode
 *
 * The register and unregister calls are @threadsafe. active() and find()
 * belong on the tick thread.
 *
 * @ingroup api_editor_sdk
 * @see `mafia-voxels/src/voxel/editor/voxel_editor.cpp` for the reference use.
 */
class IWorkspaceHost {
public:
	/// Key the service is registered under in `toast::services`
	static constexpr std::string_view service_name = "editor.workspace_host";

	/**
	 * @brief Returns an id that changes each time the editor creates its host
	 * @return Non-zero id; if it differs from the one you registered with, your registrations are gone
	 */
	[[nodiscard]]
	virtual auto instance() const -> u64 = 0;

	/**
	 * @brief Returns the workspace of the focused tab
	 * @return The workspace, or null when no tab is open
	 * @mainthread
	 */
	[[nodiscard]]
	virtual auto active() -> IWorkspace* = 0;

	/**
	 * @brief Looks up an open workspace by handle
	 * @param handle  IWorkspace::handle() value
	 * @return The workspace, or null if it's closed
	 * @mainthread
	 */
	[[nodiscard]]
	virtual auto find(u64 handle) -> IWorkspace* = 0;

	/**
	 * @brief Adds a viewport tool, registering the same pointer twice does nothing
	 * @param tool  Your tool; must stay alive until unregisterTool(), null is ignored
	 * @threadsafe
	 */
	virtual void registerTool(IWorkspaceTool* tool) = 0;

	/**
	 * @brief Removes a tool added with registerTool()
	 * @param tool  The tool
	 * @threadsafe
	 */
	virtual void unregisterTool(IWorkspaceTool* tool) = 0;

	/**
	 * @brief Adds an edit-time ticker; see PreviewTicker
	 * @param ticker  Called on the tick thread for every node of the active workspace
	 * @return Id for unregister()
	 * @threadsafe
	 */
	virtual auto registerPreviewTicker(PreviewTicker ticker) -> u64 = 0;

	/**
	 * @brief Adds a hook that runs every play-in-editor frame after early tick
	 *
	 * Use it for work the game build does in its own extension tick but that
	 * the play workspace needs in the middle of its frame, like flushing
	 * queued volumes before transforms update.
	 *
	 * @param hook  Called on the tick thread
	 * @return Id for unregister()
	 * @threadsafe
	 */
	virtual auto registerPlayHook(PlayHook hook) -> u64 = 0;

	/**
	 * @brief Removes a preview ticker or play hook
	 * @param id  Id from registerPreviewTicker() or registerPlayHook(), unknown ids are ignored
	 * @threadsafe
	 */
	virtual void unregister(u64 id) = 0;

	/**
	 * @brief Sets the spacing of the ruler's tick marks
	 *
	 * This only changes how the ruler is drawn and the snap step shown next to
	 * its labels. Where the ruler's points land is still decided by the
	 * toolbar's move snapping.
	 *
	 * @param step  Base tick spacing in meters; zero or negative resets to 0.1
	 * @threadsafe
	 */
	virtual void setRulerSnapStep(float step) = 0;

protected:
	/// Not deletable through the interface; the editor owns the host
	~IWorkspaceHost() = default;
};

}
