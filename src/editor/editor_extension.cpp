/**
 * @file editor_extension.cpp
 *
 * The editor library is loaded by the engine like any other extension
 * (`TOAST_EXTENSION` at the bottom of the class). Its job is small: own the
 * open workspaces, provide editor::IWorkspaceHost to extensions, and each tick
 * tell the renderer's editor::IViewport what to draw (which workspace,
 * camera, outlines, gizmo, Show Others).
 *
 * The C# app drives it through two sets of exported functions:
 *
 * - `toast_*_workspace`, asset helpers: called on the engine tick thread
 *   (the app marshals them with its tick-thread dispatcher).
 * - `toast_viewport_*`: plain forwards to whichever renderer provides
 *   IViewport. These come straight from Avalonia's threads, so the renderer
 *   side must be thread safe.
 *
 * Everything else goes through proto events (workspace_events.hpp).
 *
 * @ingroup api_editor_native
 * @see @ref arch_editor
 */

#include "fly_camera.hpp"
#include "play_workspace.hpp"
#include "viewport.hpp"
#include "workspace.hpp"
#include "workspace_events.hpp"
#include "workspace_host_impl.hpp"

#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <optional>
#include <span>
#include <sstream>
#include <toast/assets/asset_registry.hpp>
#include <toast/assets/assets.hpp>
#include <toast/assets/data_schema_codegen.hpp>
#include <toast/assets/prefab.hpp>
#include <toast/events/listener.hpp>
#include <toast/extensions/extension.hpp>
#include <toast/log.hpp>
#include <toast/reflect/reflect.hpp>
#include <toast/services.hpp>
#include <toast/time.hpp>
#include <toast/world/node_3d.hpp>
#include <toast/world/owners.hpp>
#include <toast/world/world_events.hpp>
#include <tuple>
#include <unordered_map>

namespace editor {

namespace _detail {

using toast::Box;
using toast::Node;
using toast::PlayWorkspace;
using toast::UID;
using toast::Workspace;

}

using namespace _detail;

/**
 * @brief The editor extension: owns workspaces, provides the workspace host and syncs the viewport
 *
 * Workspaces are registered with `toast::owners`, which owns them; this
 * class keeps a map from workspace handle to owner id (`m_workspaces`,
 * guarded by `m_mutex`) and always looks workspaces up through the owners
 * registry, so a removed owner simply isn't found.
 *
 * On a hot reload of the editor library every editing workspace is saved
 * to the reload stash and rebuilt afterwards; play sessions end.
 *
 * @ingroup api_editor_native
 */
class EditorExtension : public toast::Extension {
public:
	/**
	 * @brief Returns the loaded extension, for the C exports
	 * @return The instance, or null before init and after destroy
	 */
	static auto get() noexcept -> EditorExtension* { return s_instance; }

	/**
	 * @brief Creates and provides the workspace host and subscribes to the app-wide events
	 * @param ctx  Extension context; its module id is kept for ModuleScope in add()
	 */
	void init(toast::ExtensionContext& ctx) override {
		s_instance = this;
		m_module = ctx.module();

		m_fly_camera = std::make_unique<toast::FlyCamera>();

		m_host = std::make_unique<WorkspaceHost>([this](u64 handle) { return find(UID(handle)); });
		WorkspaceHost::install(m_host.get());
		toast::services::provide<ICaptureHooks>(m_host.get());    // before the host
		toast::services::provide<IWorkspaceHost>(m_host.get());

		m_listener.subscribe<event::SetRenderMode>([](const event::SetRenderMode& e) {
			if (auto* viewport = toast::services::get<IViewport>()) {
				viewport->setDebugView(e.mode);
			}
			return false;
		});
		m_listener.subscribe<event::RequestViewportDebugViews>([this](const event::RequestViewportDebugViews&) {
			sendDebugViews();
			return true;
		});

		// only the focused workspace answers hierarchy requests
		m_listener.subscribe<event::SetActiveWorkspace>([this](const event::SetActiveWorkspace& e) {
			Workspace::setActiveHandle(UID(e.handle));
			event::send<event::RequestHierarchyUpdate>();
			return false;
		});

		m_listener.subscribe<event::ScriptAssetReloaded>([](const event::ScriptAssetReloaded&) {
			event::send<event::RequestHierarchyUpdate>();
			return false;
		});
		m_listener.subscribe<event::AssetReplaced>([](const event::AssetReplaced&) {
			event::send<event::RequestHierarchyUpdate>();
			return false;
		});

		m_listener.subscribe<event::WorkspaceDestroy>([this](const event::WorkspaceDestroy& e) {
			destroyWorkspace(UID(e.handle));
			event::send<event::ClearUnusedAssets>();
			return false;
		});

		m_listener.subscribe<event::SetShowOthers>([this](const event::SetShowOthers& e) {
			m_show_others = e;
			m_show_others_warned = false;
			return true;
		});

		m_listener.subscribe<event::PrefabAssetReloaded>([this](const event::PrefabAssetReloaded& e) {
			forEachWorkspace([&](Workspace& workspace) {
				workspace.preparePrefabReload(e.uid);
				workspace.finishPrefabReload();
			});
			return false;
		});
	}

	/**
	 * @brief Pushes the active workspace's state to the viewport, or flies the debug camera when none is open
	 *
	 * A workspace has its own editor camera, so FlyCamera only runs with no workspace open: a game in its own
	 * window, where `renderer.editor_camera` turns it on. It uses the raw delta so it still moves while paused.
	 */
	void tick(toast::ExtensionContext& /*ctx*/) override {
		syncViewport();
		if (find(Workspace::activeHandle()) == nullptr) {
			m_fly_camera->tick(static_cast<float>(::Time::rawDelta()));
		} else {
			m_fly_camera->stop();
		}
	}

	/**
	 * @brief Rebuilds the workspaces saved by beforeReload() and restores the active one
	 * @param ctx  Extension context holding the `workspaces` stash
	 */
	void afterReload(toast::ExtensionContext& ctx) override {
		// reads the layout beforeReload() wrote. a workspace that fails to
		// rebuild is skipped; a truncated stash throws out of the loop and
		// leaves whatever was rebuilt so far
		auto bytes = ctx.takeStash("workspaces");
		if (!bytes) {
			return;
		}
		try {
			const u8* cursor = bytes->data();
			const auto read = [&](auto& value) {
				std::memcpy(&value, cursor, sizeof(value));
				cursor += sizeof(value);
			};
			u64 active = 0;
			u32 count = 0;
			read(active);
			read(count);
			for (u32 i = 0; i < count; ++i) {
				u64 handle = 0;
				u64 size = 0;
				read(handle);
				read(size);
				toast::EditorCameraController::View view;
				read(view);
				assets::Prefab tree(std::span<const u8>(cursor, static_cast<usize>(size)));
				cursor += size;
				const auto readText = [&] {
					u32 length = 0;
					read(length);
					std::string text(reinterpret_cast<const char*>(cursor), length);
					cursor += length;
					return text;
				};
				const std::string root_name = readText();
				const std::string source_path = readText();
				auto workspace = std::make_unique<toast::Workspace>(UID(handle), tree, root_name, source_path);
				if (workspace->isValid()) {
					workspace->setCameraView(view);
					add(std::move(workspace));
				}
			}
			Workspace::setActiveHandle(UID(active));
		} catch (const std::exception& e) { TOAST_ERROR("Editor", "Could not restore the workspaces: {}", e.what()); }
	}

	/**
	 * @brief Saves every editing workspace to the reload stash, then removes them all
	 * @param ctx  Extension context to stash into
	 */
	void beforeReload(toast::ExtensionContext& ctx) override {
		// stash layout, native endian, no padding between fields:
		//   u64 active handle, u32 count, then per workspace:
		//   u64 handle, u64 tree size, EditorCameraController::View (raw),
		//   tree bytes (binary editor snapshot),
		//   u32 + root name bytes, u32 + source path bytes
		// View is copied raw, so changing its layout across a reload breaks
		// the restore for that one reload
		std::vector<u8> bytes;
		const auto write = [&](const auto& value) {
			const auto* raw = reinterpret_cast<const u8*>(&value);
			bytes.insert(bytes.end(), raw, raw + sizeof(value));
		};
		std::vector<std::tuple<u64, toast::EditorCameraController::View, std::vector<u8>, std::string, std::string>> trees;
		{
			std::scoped_lock lock(m_mutex);
			for (const auto& [uid, owner] : m_workspaces) {
				auto* workspace = dynamic_cast<Workspace*>(toast::owners::find(owner));
				// a play session ends with the reload
				if (workspace == nullptr || dynamic_cast<toast::PlayWorkspace*>(workspace) != nullptr || !workspace->isValid()) {
					continue;
				}
				trees.emplace_back(uid, workspace->cameraView(), workspace->snapshotBytes(), workspace->name(), workspace->sourcePath());
			}
		}
		write(Workspace::activeHandle().data());
		write(static_cast<u32>(trees.size()));
		for (const auto& [uid, view, tree, root_name, source_path] : trees) {
			write(uid);
			write(static_cast<u64>(tree.size()));
			write(view);
			bytes.insert(bytes.end(), tree.begin(), tree.end());
			for (const std::string* text : {&root_name, &source_path}) {
				write(static_cast<u32>(text->size()));
				bytes.insert(bytes.end(), text->begin(), text->end());
			}
		}
		ctx.stash("workspaces", std::move(bytes));

		// they hold nodes of what is about to unload so rebuild from the stash
		{
			std::scoped_lock lock(m_mutex);
			for (const auto& [uid, owner] : m_workspaces) {
				toast::owners::remove(owner);
			}
			m_workspaces.clear();
		}
		clearViewport();
	}

	/// Clears the viewport and withdraws the host so extensions drop their registrations; the context is unused
	void unload(toast::ExtensionContext& /*ctx*/) override {
		clearViewport();
		// extensions see the host go and register again with the next one
		toast::services::withdraw<IWorkspaceHost>(m_host.get());
		toast::services::withdraw<ICaptureHooks>(m_host.get());
		WorkspaceHost::install(nullptr);
	}

	/// Final teardown: forgets the workspaces (the engine removes the owners) and frees the host; the context is unused
	void destroy(toast::ExtensionContext& /*ctx*/) override {
		// the engine removes the owners with the extension
		Workspace::setActiveHandle(UID(0));
		m_workspaces.clear();
		m_fly_camera.reset();
		toast::services::withdraw<IWorkspaceHost>(m_host.get());
		toast::services::withdraw<ICaptureHooks>(m_host.get());
		WorkspaceHost::install(nullptr);
		m_host.reset();
		s_instance = nullptr;
	}

	/**
	 * @brief Registers a workspace as a node owner under the editor module and remembers its handle
	 * @tparam T         Workspace or PlayWorkspace
	 * @param workspace  The workspace; ownership moves to `toast::owners`
	 * @return Its handle
	 */
	template<typename T>
	auto add(std::unique_ptr<T> workspace) -> UID {
		const UID uid = workspace->handle();
		// a scene opens, nothing from the last one may linger
		event::send<event::SceneChanged>();
		// owner must be the editor or it outlives the code of its vtable
		toast::ModuleScope scope(m_module);
		const UID owner = toast::owners::add(std::move(workspace));
		std::scoped_lock lock(m_mutex);
		m_workspaces[uid.data()] = owner;
		return uid;
	}

	/**
	 * @brief Looks up an open workspace by handle
	 * @param uid  Workspace handle
	 * @return The workspace, or null
	 * @threadsafe
	 */
	[[nodiscard]]
	auto find(UID uid) -> Workspace* {
		UID owner;
		{
			std::scoped_lock lock(m_mutex);
			const auto it = m_workspaces.find(uid.data());
			if (it == m_workspaces.end()) {
				return nullptr;
			}
			owner = it->second;
		}
		return dynamic_cast<Workspace*>(toast::owners::find(owner));
	}

	/**
	 * @brief Closes a workspace: removes the owner (which destroys it) and clears the active handle if it was active
	 * @param uid  Workspace handle; unknown handles are ignored
	 */
	void destroyWorkspace(UID uid) {
		UID owner;
		{
			std::scoped_lock lock(m_mutex);
			const auto it = m_workspaces.find(uid.data());
			if (it == m_workspaces.end()) {
				return;
			}
			owner = it->second;
			m_workspaces.erase(it);
		}
		toast::owners::remove(owner);
		// stop, close and reload all end a scene
		event::send<event::SceneChanged>();
		if (Workspace::activeHandle().data() == uid.data()) {
			Workspace::setActiveHandle(UID(0));
		}
	}

private:
	/**
	 * @brief Calls `fn` on every open workspace, outside the lock so `fn` may open or close workspaces
	 * @tparam F  Callable taking `Workspace&`
	 * @param fn  The callback
	 */
	template<typename F>
	void forEachWorkspace(F&& fn) {
		std::vector<UID> owners;
		{
			std::scoped_lock lock(m_mutex);
			for (const auto& [_, owner] : m_workspaces) {
				owners.push_back(owner);
			}
		}
		for (const UID owner : owners) {
			if (auto* workspace = dynamic_cast<Workspace*>(toast::owners::find(owner))) {
				fn(*workspace);
			}
		}
	}

	/// Detaches every workspace from the viewport: owner, secondary owner, camera override, outlines and gizmo
	static void clearViewport() {
		if (auto* viewport = toast::services::get<IViewport>()) {
			viewport->setOwner(nullptr);
			viewport->setSecondaryOwner(nullptr, glm::mat4(1.0F), nullptr);
			viewport->setCameraOverride(nullptr);
			viewport->setOutlined({});
			if (viewport->supportsGizmoPass()) {
				viewport->setGizmoDrawList(nullptr);
			}
		}
	}

	/// Sends the renderer's debug view names as `ViewportDebugViews`, empty with no viewport
	void sendDebugViews() {
		event::ViewportDebugViews views;
		if (const auto* viewport = toast::services::get<IViewport>()) {
			views.views = viewport->debugViews();
		}
		event::send<event::ViewportDebugViews>(std::move(views));
	}

	/// Tells the renderer what to draw this frame
	void syncViewport() {
		// runs every engine tick. the viewport service can appear or vanish
		// at any time (renderer reload), so nothing is cached but the
		// pointer used to notice that change. with no viewport, extension
		// gizmo outlines are still drained so they don't pile up
		auto* viewport = toast::services::get<IViewport>();
		// a renderer that comes or goes brings its own view modes
		if (viewport != m_last_viewport) {
			m_last_viewport = viewport;
			sendDebugViews();
		}
		if (viewport == nullptr) {
			if (auto* gizmos = toast::services::get<toast::gizmo::IGizmos>()) {
				static_cast<void>(gizmos->takeOutlines());
			}
			return;
		}

		Workspace* active = find(Workspace::activeHandle());
		viewport->setDebugDrawEnabled(true);
		viewport->setOwner(active);

		// Show Others: while editing a prefab, draw the level it's placed in
		// around it. the level is drawn as a second owner with a transform
		// that moves the chosen instance onto the prefab root you're
		// editing, and that instance itself is hidden so you don't see it
		// twice. warns once per SetShowOthers if the level isn't open or no
		// longer holds the instance
		const toast::INodeOwner* other = nullptr;
		glm::mat4 other_transform(1.0F);
		const Node* hidden = nullptr;
		if (active != nullptr && m_show_others.show && m_show_others.workspace == Workspace::activeHandle().data()) {
			Workspace* level = find(UID(m_show_others.source_workspace));
			// an opened prefab workspace has the prefab asset uid as its handle
			Box<Node> instance =
			    level != nullptr ? level->findPrefabInstance(Workspace::activeHandle(), m_show_others.source_instance) : Box<Node> {};
			const toast::Node3D* root =
			    active->isValid() ? reflect_cast<toast::Node3D>(const_cast<Node*>(&active->rootNode())) : nullptr;
			if (auto spatial = instance.as<toast::Node3D>(); spatial.exists() && root != nullptr) {
				// the level moves so the instance lands on the prefab root
				spatial->syncTransform();
				root->syncTransform();
				other = level;
				other_transform = root->getWorldTransform() * glm::inverse(spatial->getWorldTransform());
				hidden = &*instance;
			} else if (!m_show_others_warned) {
				m_show_others_warned = true;
				TOAST_WARN(
				    "Editor",
				    "Show Others: level {} {} the prefab instance",
				    m_show_others.source_workspace,
				    level == nullptr ? "is not open, cannot find" : "does not hold"
				);
			}
		}
		viewport->setSecondaryOwner(other, other_transform, hidden);

		// outlines are the selection plus whatever extension gizmos asked for
		// this frame (by node uid, mapped to render ids). the transform
		// gizmo is drawn here too: handed to the renderer's gizmo pass, or
		// as debug lines without one. game_view tells the renderer to hide
		// editor-only overlays while playing through the game camera
		std::vector<u64> outlined;
		bool game_view = false;
		bool gizmo_drawn = false;
		if (active != nullptr) {
			// a live game shows no editor selection
			if (!active->isPlaying()) {
				active->collectOutlinedRids(outlined);
				active->drawGizmo();
				gizmo_drawn = true;
			}
			game_view = active->isPlaying() && active->usesGameCamera();
		}
		// a gizmo pass keeps its last list, so clear it when nothing drew one
		if (!gizmo_drawn && viewport->supportsGizmoPass()) {
			viewport->setGizmoDrawList(nullptr);
		}

		if (auto* gizmos = toast::services::get<toast::gizmo::IGizmos>()) {
			gizmos->setPointer(active != nullptr ? active->gizmoPointer() : toast::gizmo::Pointer {});
			for (const auto& [node, color] : gizmos->takeOutlines()) {
				if (active != nullptr) {
					if (const u64 rid = active->ridOf(node); rid != 0) {
						outlined.push_back(rid);
					}
				}
			}
		}
		viewport->setOutlined(std::move(outlined));
		viewport->setGameView(game_view);
	}

	static inline EditorExtension* s_instance = nullptr;    ///< Value of get()

	std::unique_ptr<WorkspaceHost> m_host;                  ///< The host provided to extensions
	std::unique_ptr<toast::FlyCamera> m_fly_camera;         ///< `renderer.editor_camera` outside a workspace
	IViewport* m_last_viewport = nullptr;                   ///< Viewport seen last tick, to notice a renderer change

	event::Listener m_listener;                             ///< App-wide event subscriptions
	event::SetShowOthers m_show_others;                     ///< Last Show Others request
	bool m_show_others_warned = false;                      ///< The Show Others warning was logged
	toast::ModuleId m_module;                               ///< This library's module, so owners are tied to it
	std::mutex m_mutex;                                     ///< Guards `m_workspaces`
	std::unordered_map<u64, UID> m_workspaces;              ///< Workspace handle to owner id
};

}

TOAST_EXTENSION(editor::EditorExtension)

namespace _detail {

/**
 * @brief What the workspace exports return to C#; all zero on failure
 * @ingroup api_editor_native
 */
struct workspace_result {
	uint64_t uid;        ///< Workspace handle
	const char* name;    ///< Root name; valid until the next export call on the same thread
};

/**
 * @brief Builds a result, keeping the name in a thread-local string so the pointer outlives the call
 * @param uid   Workspace handle
 * @param name  Root name
 * @return The result
 */
static auto resultOf(toast::UID uid, const std::string& name) -> workspace_result {
	static thread_local std::string s_name;
	s_name = name;
	return {.uid = uid.data(), .name = s_name.c_str()};
}

}

using namespace ::_detail;

extern "C" {

/**
 * @brief Opens a new, unsaved scene whose root is a node of `type`
 * @param type  Reflected node type name
 * @return The new workspace, or zeros
 */
TOAST_EXTENSION_EXPORT auto toast_create_workspace(const char* type) noexcept -> workspace_result {
	auto* editor = editor::EditorExtension::get();
	if (editor == nullptr || type == nullptr) {
		return {};
	}
	const toast::UID uid = toast::UID::make();
	auto workspace = std::make_unique<toast::Workspace>(std::string_view(type), uid);
	const std::string name = workspace->name();
	editor->add(std::move(workspace));
	return resultOf(uid, name);
}

/**
 * @brief Opens a scene or prefab asset in a new workspace whose handle is the asset UID
 * @param uid_text  Asset UID as text
 * @return The workspace, or zeros if it's already open or failed to load
 */
TOAST_EXTENSION_EXPORT auto toast_open_workspace(const char* uid_text) noexcept -> workspace_result {
	auto* editor = editor::EditorExtension::get();
	if (editor == nullptr || uid_text == nullptr) {
		return {};
	}
	const toast::UID uid(toast::UID::fromString(uid_text));
	if (editor->find(uid) != nullptr) {
		TOAST_ERROR("Editor", "Trying to open workspace {} which is already open", uid);
		return {};
	}
	auto workspace = std::make_unique<toast::Workspace>(uid);
	if (!workspace->isValid()) {
		TOAST_ERROR("Editor", "Failed to load asset {} into workspace", uid);
		return {};
	}
	const std::string name = workspace->name();
	editor->add(std::move(workspace));
	return resultOf(uid, name);
}

/**
 * @brief Opens an asset's workspace from another text file, such as an autosave to recover
 * @param uid_text    Asset UID as text; becomes the handle
 * @param source_uri  Text `.tnode` file to read
 * @return The workspace, or zeros if it's already open or failed to load
 */
TOAST_EXTENSION_EXPORT auto toast_open_workspace_from(const char* uid_text, const char* source_uri) noexcept -> workspace_result {
	auto* editor = editor::EditorExtension::get();
	if (editor == nullptr || uid_text == nullptr || source_uri == nullptr) {
		return {};
	}
	const toast::UID uid(toast::UID::fromString(uid_text));
	if (editor->find(uid) != nullptr) {
		TOAST_ERROR("Editor", "Trying to open workspace {} which is already open", uid);
		return {};
	}
	auto workspace = std::make_unique<toast::Workspace>(uid, std::string_view(source_uri));
	if (!workspace->isValid()) {
		TOAST_ERROR("Editor", "Failed to load {} into workspace {}", source_uri, uid);
		return {};
	}
	const std::string name = workspace->name();
	editor->add(std::move(workspace));
	return resultOf(uid, name);
}

/**
 * @brief Starts play-in-editor: clones a workspace into a new PlayWorkspace with a fresh handle
 * @param source_handle  Workspace to play
 * @param simulate       Nonzero for Simulate (Shift+F5), zero for Play; scripts read it with node:playMode()
 * @return The play workspace, or zeros; the app then makes it active
 */
TOAST_EXTENSION_EXPORT auto toast_play_workspace(uint64_t source_handle, uint8_t simulate) noexcept -> workspace_result {
	auto* editor = editor::EditorExtension::get();
	if (editor == nullptr) {
		return {};
	}
	toast::Workspace* source = editor->find(toast::UID(source_handle));
	if (source == nullptr || !source->isValid()) {
		TOAST_ERROR("Editor", "Trying to play workspace {} which doesn't exist or is invalid", source_handle);
		return {};
	}

	std::optional<editor::CaptureScope> capture(std::in_place, *source);
	assets::Prefab prefab(source->rootNode());
	capture.reset();
	const toast::UID handle = toast::UID::make();
	auto play =
	    std::make_unique<toast::PlayWorkspace>(handle, prefab, simulate != 0 ? toast::PlayMode::simulate : toast::PlayMode::play);
	if (!play->isValid()) {
		TOAST_ERROR("Editor", "Failed to clone workspace {} for play mode", source_handle);
		return {};
	}
	// the copy's root comes from the play handle, which no asset has; its Prefab field shows the scene instead.
	// A scene root often stores no prefab uid of its own and the field falls back to the workspace handle,
	// which for an opened scene is the scene's asset uid, so do the same here
	const toast::UID origin = source->rootNode().sourcePrefab().uid();
	play->showOrigin(origin.data() != 0 ? origin : source->handle());
	play->inheritEditorCamera(*source);
	const std::string name = play->name();
	editor->add(std::move(play));
	return resultOf(handle, name);
}

/**
 * @brief Renames the root node inside a prefab file, after the asset browser renames the file
 * @param path      File path on disk
 * @param new_name  New root name
 */
TOAST_EXTENSION_EXPORT void toast_rename_prefab_root(const char* path, const char* new_name) noexcept {
	if (path == nullptr || new_name == nullptr) {
		return;
	}
	// read the whole file, tell binary from text by the "TNODE\0" magic,
	// change the first node's name and write it back in the same format.
	// any failure leaves the file as it was, except a failing write after
	// the truncate
	try {
		std::ifstream in(path, std::ios::binary | std::ios::ate);
		if (!in.is_open()) {
			return;
		}
		const auto size = static_cast<std::size_t>(in.tellg());
		in.seekg(0, std::ios::beg);
		std::vector<uint8_t> bytes(size);
		if (!in.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(size))) {
			return;
		}
		in.close();

		const bool is_binary = bytes.size() >= 6 && bytes[0] == 'T' && bytes[1] == 'N' && bytes[2] == 'O' && bytes[3] == 'D' &&
		                       bytes[4] == 'E' && bytes[5] == '\0';

		std::unique_ptr<assets::Prefab> prefab;
		if (is_binary) {
			prefab = std::make_unique<assets::Prefab>(std::span<const uint8_t> {bytes});
		} else {
			std::istringstream text {std::string(reinterpret_cast<const char*>(bytes.data()), bytes.size())};
			prefab = std::make_unique<assets::Prefab>(text);
		}
		if (!prefab || prefab->nodes.empty()) {
			return;
		}
		prefab->nodes[0].name = new_name;

		std::ofstream out(path, std::ios::binary | std::ios::trunc);
		if (is_binary) {
			const auto written = prefab->toBinary();
			out.write(reinterpret_cast<const char*>(written.data()), static_cast<std::streamsize>(written.size()));
		} else {
			const auto text = prefab->toFile();
			out.write(text.data(), static_cast<std::streamsize>(text.size()));
		}
	} catch (const std::exception& e) { TOAST_ERROR("Editor", "toast_rename_prefab_root: {}", e.what()); }
}

/**
 * @brief Writes a new prefab file holding one node of a type, named after the file
 * @param path       File to create
 * @param node_type  Reflected node type name
 */
TOAST_EXTENSION_EXPORT void toast_create_tnode(const char* path, const char* node_type) noexcept {
	if (path == nullptr || node_type == nullptr) {
		return;
	}
	// builds a throwaway Workspace (handle all ones) just to get a properly
	// initialized root node, serializes it, and lets it die. it subscribes
	// to events for that moment like any workspace

	try {
		const auto stem = std::filesystem::path(path).stem().string();
		toast::Workspace scratch(std::string_view(node_type), toast::UID(static_cast<uint64_t>(-1ULL)));
		assets::Prefab prefab(scratch.rootNode());
		if (!prefab.nodes.empty()) {
			prefab.nodes[0].name = stem;
		}
		const auto bytes = prefab.serialize(assets::SaveMode::editor);
		std::ofstream out(path, std::ios::binary);
		out.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
	} catch (const std::exception& e) { TOAST_ERROR("Editor", "toast_create_tnode: {}", e.what()); }
}

/**
 * @brief Writes a prefab asset in game format for a build
 * @param uid_text  Asset UID as text
 * @param out_path  Output file; if the asset can't be loaded, this file is read as a staged text prefab and baked in place
 * @return 1 on success, 0 on failure
 */
TOAST_EXTENSION_EXPORT auto toast_bake_asset(const char* uid_text, const char* out_path) noexcept -> int {
	if (uid_text == nullptr || out_path == nullptr) {
		return 0;
	}
	// game format drops editor-only data. the fallback covers assets the
	// running project doesn't know yet: the build stages the text file at
	// out_path, and we convert it there
	try {
		const toast::UID uid(toast::UID::fromString(uid_text));
		std::vector<uint8_t> bytes;
		auto prefab = assets::load<assets::Prefab>(uid);
		if (prefab.hasValue()) {
			bytes = prefab->serialize(assets::SaveMode::game);
		} else {
			TOAST_WARN("Editor", "toast_bake_asset: could not load node {}, baking the staged file instead", uid_text);
			std::ifstream in(out_path, std::ios::binary);
			if (!in.is_open()) {
				TOAST_ERROR("Editor", "toast_bake_asset: cannot read staged file {}", out_path);
				return 0;
			}
			std::istringstream text {
			  std::string {std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()}
			};
			bytes = assets::Prefab(text).serialize(assets::SaveMode::game);
		}
		std::ofstream out(out_path, std::ios::binary | std::ios::trunc);
		if (!out.is_open()) {
			TOAST_ERROR("Editor", "toast_bake_asset: cannot open output path {}", out_path);
			return 0;
		}
		out.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
		return out.good() ? 1 : 0;
	} catch (const std::exception& e) { TOAST_ERROR("Editor", "toast_bake_asset: {}", e.what()); }
	return 0;
}

/**
 * @brief Writes the LuaLS classes for every data schema in the project (`Schemas.EnemyStats` and so on)
 * @param out_path  Destination `.d.lua`, UTF-8
 * @return 1 if the file was written, 0 otherwise
 */
TOAST_EXTENSION_EXPORT auto toast_generate_data_schema_stubs(const char* out_path) noexcept -> int {
	if (out_path == nullptr) {
		return 0;
	}
	try {
		return assets::generateDataSchemaLuaStubs(std::filesystem::path(reinterpret_cast<const char8_t*>(out_path))) ? 1 : 0;
	} catch (const std::exception& e) {
		TOAST_ERROR("Editor", "Writing the data schema stubs failed: {}", e.what());
		return 0;
	}
}

/**
 * @brief Writes one LuaLS class per registered asset type, so scripts get `Texture`, `Prefab` and friends
 * @param out_path  Destination `.d.lua`, UTF-8
 * @return 1 if the file was written, 0 otherwise
 */
TOAST_EXTENSION_EXPORT auto toast_generate_asset_type_stubs(const char* out_path) noexcept -> int {
	if (out_path == nullptr) {
		return 0;
	}
	try {
		const std::filesystem::path path(reinterpret_cast<const char8_t*>(out_path));
		std::error_code ec;
		std::filesystem::create_directories(path.parent_path(), ec);
		std::ofstream file(path, std::ios::binary | std::ios::trunc);
		const std::string text = assets::registry::luaStubs();
		file.write(text.data(), static_cast<std::streamsize>(text.size()));
		return file.good() ? 1 : 0;
	} catch (const std::exception& e) {
		TOAST_ERROR("Editor", "Writing the asset type stubs failed: {}", e.what());
		return 0;
	}
}
}

namespace _detail {

/**
 * @brief Looks up the renderer's viewport on every call, since a renderer can come and go
 * @return The viewport, or null
 */
static auto viewportOrNull() -> editor::IViewport* {
	return toast::services::get<editor::IViewport>();
}

}

// the c# viewport talks to the editor and the editor forwards to whichever renderer provided a viewport
extern "C" {

/**
 * @brief Forwards to IViewport::getFrame()
 * @param dst           Pixel buffer
 * @param dst_capacity  Buffer size in bytes
 * @param out           Frame info
 * @return The viewport's result, or 0 with no viewport
 */
TOAST_EXTENSION_EXPORT auto toast_viewport_get_frame(void* dst, uint32_t dst_capacity, editor::ViewportFrame* out) noexcept
    -> int {
	auto* viewport = viewportOrNull();
	return viewport != nullptr ? viewport->getFrame(dst, dst_capacity, out) : 0;
}

/// Forwards to IViewport::requestReadback()
TOAST_EXTENSION_EXPORT void toast_viewport_request_readback() noexcept {
	if (auto* viewport = viewportOrNull()) {
		viewport->requestReadback();
	}
}

/**
 * @brief Forwards to IViewport::resize()
 * @param width   Pixels
 * @param height  Pixels
 */
TOAST_EXTENSION_EXPORT void toast_viewport_resize(uint32_t width, uint32_t height) noexcept {
	if (auto* viewport = viewportOrNull()) {
		viewport->resize(width, height);
	}
}

/**
 * @brief Forwards to IViewport::enableShared()
 * @param adapter_luid  The app's GPU LUID (Windows)
 * @param adapter_uuid  The app's GPU UUID, 16 bytes (Linux)
 * @return 1 if shared frames are on, else 0
 */
TOAST_EXTENSION_EXPORT auto toast_viewport_enable_shared(uint64_t adapter_luid, const uint8_t* adapter_uuid) noexcept -> int {
	auto* viewport = viewportOrNull();
	return viewport != nullptr && viewport->enableShared(adapter_luid, adapter_uuid) ? 1 : 0;
}

/// Forwards to IViewport::disableShared()
TOAST_EXTENSION_EXPORT void toast_viewport_disable_shared() noexcept {
	if (auto* viewport = viewportOrNull()) {
		viewport->disableShared();
	}
}

/**
 * @brief Forwards to IViewport::getSharedFrame()
 * @param out  Latest frame info
 * @return The viewport's result, or -1 with no viewport
 */
TOAST_EXTENSION_EXPORT auto toast_viewport_get_shared_frame(editor::ViewportSharedFrame* out) noexcept -> int {
	auto* viewport = viewportOrNull();
	return viewport != nullptr ? viewport->getSharedFrame(out) : -1;
}

/**
 * @brief Forwards to IViewport::exportSharedSlot()
 * @param generation  Swapchain generation
 * @param slot        Slot index
 * @param out         Handles; must not be null
 * @return 1 on success, else 0
 */
TOAST_EXTENSION_EXPORT auto
    toast_viewport_export_shared_slot(uint64_t generation, uint32_t slot, editor::ViewportSharedHandles* out) noexcept -> int {
	auto* viewport = viewportOrNull();
	return viewport != nullptr && out != nullptr && viewport->exportSharedSlot(generation, slot, out) ? 1 : 0;
}

/**
 * @brief Forwards to IViewport::holdSharedSlot()
 * @param generation  Swapchain generation
 * @param slot        Slot index
 * @param frame_id    Frame the app wants to show
 * @return 1 if held, else 0
 */
TOAST_EXTENSION_EXPORT auto toast_viewport_hold_shared_slot(uint64_t generation, uint32_t slot, uint64_t frame_id) noexcept
    -> int {
	auto* viewport = viewportOrNull();
	return viewport != nullptr && viewport->holdSharedSlot(generation, slot, frame_id) ? 1 : 0;
}

/**
 * @brief Forwards to IViewport::releaseSharedSlot()
 * @param generation  Swapchain generation
 * @param slot        Slot index
 * @param consumed    Non-zero if the app presented it
 */
TOAST_EXTENSION_EXPORT void toast_viewport_release_shared_slot(uint64_t generation, uint32_t slot, int consumed) noexcept {
	if (auto* viewport = viewportOrNull()) {
		viewport->releaseSharedSlot(generation, slot, consumed != 0);
	}
}

/**
 * @brief Forwards to IViewport::setWindowState()
 * @param focused    Non-zero if the editor window has focus
 * @param minimized  Non-zero if it's minimized
 */
TOAST_EXTENSION_EXPORT void toast_viewport_set_window_state(int focused, int minimized) noexcept {
	if (auto* viewport = viewportOrNull()) {
		viewport->setWindowState(focused != 0, minimized != 0);
	}
}

/**
 * @brief Tells the app whether a renderer provides a viewport right now
 * @return 1 or 0
 */
TOAST_EXTENSION_EXPORT auto toast_viewport_available() noexcept -> int {
	return viewportOrNull() != nullptr ? 1 : 0;
}
}
