/**
 * @file workspace.cpp
 *
 * Most of the file is eventSubscriptions(), which wires the app's editing
 * events (create, delete, rename, move, field edits, copy and paste, save)
 * to the node tree. Each handler checks the event's workspace handle and
 * returns false for other workspaces so the event reaches the right one.
 *
 * @ingroup api_editor_native
 */

#include "workspace.hpp"

#include "gizmo_pick.hpp"
#include "play_workspace.hpp"
#include "viewport.hpp"
#include "workspace_events.hpp"
#include "workspace_host_impl.hpp"

#include <algorithm>
#include <charconv>
#include <glm/trigonometric.hpp>
#include <sstream>
#include <toast/assets/assets.hpp>
#include <toast/assets/prefab.hpp>
#include <toast/debug/node_handles.hpp>
#include <toast/events/signal_bindings.hpp>
#include <toast/events/signals_events.hpp>
#include <toast/scripting/lua_state.hpp>
#include <toast/scripting/lua_value_codec.hpp>
#include <toast/scripting/script_vars.hpp>
#include <toast/services.hpp>
#include <toast/time.hpp>
#include <toast/window/window_events.hpp>
#include <toast/world/node.hpp>
#include <toast/world/node_3d.hpp>
#include <toast/world/picking.hpp>
#include <toast/world/tree_lock.hpp>

namespace toast {

namespace _detail {

/// Mouse listener priority for the gizmo, so it sees clicks before scene picking
constexpr char k_gizmo_input_priority = 33;

// SDL key codes and modifier bits, as the app sends them in WindowKey and WindowMouseButton
constexpr int k_sdl_left_shift = 0x400000E1;     ///< `SDLK_LSHIFT`
constexpr int k_sdl_right_shift = 0x400000E5;    ///< `SDLK_RSHIFT`
constexpr int k_sdl_left_ctrl = 0x400000E0;      ///< `SDLK_LCTRL`
constexpr int k_sdl_right_ctrl = 0x400000E4;     ///< `SDLK_RCTRL`
constexpr int k_sdl_mod_shift = 0x0003;          ///< `SDL_KMOD_SHIFT`, either side
constexpr int k_sdl_mod_ctrl = 0x00C0;           ///< `SDL_KMOD_CTRL`, either side
constexpr int k_sdl_mod_alt = 0x0300;            ///< `SDL_KMOD_ALT`, either side
constexpr int k_sdl_key_right = 0x4000004F;      ///< `SDLK_RIGHT`
constexpr int k_sdl_key_left = 0x40000050;       ///< `SDLK_LEFT`
constexpr int k_sdl_key_down = 0x40000051;       ///< `SDLK_DOWN`
constexpr int k_sdl_key_up = 0x40000052;         ///< `SDLK_UP`

// TODO: i didnt know where to place the ray picking shit since theres no physics class yet, MOVE THIS SOMEWHERE ELSE!

/**
 * @brief Finds the closest points between two infinite lines
 * @param p1  Point on the first line
 * @param d1  First line's direction
 * @param p2  Point on the second line
 * @param d2  Second line's direction
 * @return Parameters along each line, for parallel lines the first is 0
 */
static auto closestPointsBetweenLines(const glm::vec3 p1, const glm::vec3 d1, const glm::vec3 p2, const glm::vec3 d2) noexcept
    -> std::pair<float, float> {
	const glm::vec3 r = p1 - p2;
	const float a = glm::dot(d1, d1);
	const float b = glm::dot(d1, d2);
	const float c = glm::dot(d2, d2);
	const float d = glm::dot(d1, r);
	const float e = glm::dot(d2, r);
	const float denom = (a * c) - (b * b);

	if (std::abs(denom) < 1e-6f) {
		return {0.0f, c > 1e-6f ? e / c : 0.0f};
	}

	const float t1 = ((b * e) - (c * d)) / denom;
	const float t2 = ((a * e) - (b * d)) / denom;
	return {t1, t2};
}

/**
 * @brief Returns the world direction of an axis handle
 * @param handle       `axis_x`, `axis_y` or `axis_z`
 * @param orientation  Gizmo orientation
 * @return The axis, or zero for any other handle
 */
static auto axisDirectionFor(const GizmoHandle handle, const glm::quat& orientation) noexcept -> glm::vec3 {
	switch (handle) {
		case GizmoHandle::axis_x: return orientation * glm::vec3(1, 0, 0);
		case GizmoHandle::axis_y: return orientation * glm::vec3(0, 1, 0);
		case GizmoHandle::axis_z: return orientation * glm::vec3(0, 0, 1);
		default: return glm::vec3(0.0f);
	}
}

/**
 * @brief Intersects a ray with a plane
 * @param ray           Ray
 * @param plane_point   Point on the plane
 * @param plane_normal  Plane normal
 * @return Distance along the ray, or empty if parallel or behind the origin
 */
static auto rayPlaneIntersect(const Ray& ray, const glm::vec3 plane_point, const glm::vec3 plane_normal) noexcept
    -> std::optional<float> {
	const float denom = glm::dot(ray.direction, plane_normal);
	if (std::abs(denom) < 1e-6f) {
		return std::nullopt;
	}
	const float t = glm::dot(plane_point - ray.origin, plane_normal) / denom;
	if (t < 0.0f) {
		return std::nullopt;
	}
	return t;
}

}

using namespace _detail;

/**
 * @brief Read-only streambuf over a byte vector, so bytes can be parsed as a text prefab
 * @ingroup api_editor_native
 */
struct VectorStreamBuf : std::streambuf {
	/**
	 * @brief Points the get area at the vector; nothing is copied
	 * @param vec  Bytes; must outlive the buffer
	 */
	VectorStreamBuf(const std::vector<uint8_t>& vec) {
		char* p = const_cast<char*>(reinterpret_cast<const char*>(vec.data()));
		setg(p, p, p + vec.size());
	}
};

using scripting::LuaVarDesc;
using scripting::LuaVarKind;
using scripting::parseLuaValue;
using scripting::stringifyLuaValue;

/// Copied nodes as a prefab; static, so you can copy in one workspace and paste in another
static std::unique_ptr<assets::Prefab> s_clipboard;

/**
 * @brief What History calls a reflected field: its `Name` attribute, else the member name without `m_`,
 * with spaces and a capital, the way the Inspector shows it ("m_scripts" -> "Scripts")
 * @param field Reflected field
 * @return Label
 */
static auto fieldLabel(const FieldInfo& field) -> std::string {
	if (const nlohmann::json* attributes = field.attributeMap(); attributes != nullptr && attributes->contains("Name")) {
		const auto& name = (*attributes)["Name"];
		if (name.is_array() && !name.empty() && name[0].is_string()) {
			return name[0].get<std::string>();
		}
	}
	std::string label(field.name);
	if (label.starts_with("m_")) {
		label.erase(0, 2);
	}
	std::ranges::replace(label, '_', ' ');
	if (!label.empty()) {
		label[0] = static_cast<char>(std::toupper(static_cast<unsigned char>(label[0])));
	}
	return label;
}

/**
 * @brief Builds a history label
 * @param operation  Kind of change
 * @param node       Node it's about; fills UID and name when it exists
 * @param subject    Label text
 * @param previous   Value before
 * @param current    Value after
 * @return The context
 */
static auto historyContext(
    event::HistoryOperation operation, const Box<Node>& node = {}, std::string subject = {}, std::string previous = {},
    std::string current = {}
) -> WorkspaceHistory::Context {
	WorkspaceHistory::Context context;
	context.operation = operation;
	if (node.exists()) {
		context.node = node->uid();
		context.node_name = node->name();
	}
	context.subject = std::move(subject);
	context.previous_value = std::move(previous);
	context.current_value = std::move(current);
	return context;
}

/**
 * @brief Formats a field the way the Inspector shows it
 * @param node   Node
 * @param field  Field
 * @return Rotations as Euler degrees "x y z", node references as a UID string, the rest in prefab text form
 */
static auto inspectorValue(Node& node, const FieldInfo& field) -> std::string {
	std::any value = field.get(&node);
	if (field.value_type == FieldType::quaternion_t && !field.is_array) {
		auto degrees = glm::degrees(glm::eulerAngles(std::any_cast<glm::quat>(value)));
		return std::format("{} {} {}", degrees.x, degrees.y, degrees.z);
	}
	if (field.value_type == FieldType::uid_t && !field.is_array) {
		if (auto* box = std::any_cast<Box<Node>>(&value)) {
			return box->exists() ? (*box)->uid().get() : "";
		}
	}
	return assets::Prefab::stringifyValue(field.value_type, field.is_array, value);
}

/**
 * @brief Finds the field a drag changes, for the history entry
 * @param tool    Active tool
 * @param handle  Handle being dragged
 * @param node    Focused node
 * @return `world_position`, `world_rotation`, `world_scale`, or the size handle's field; null if none
 */
static auto gizmoField(GizmoTool tool, GizmoHandle handle, Node& node) -> const FieldInfo* {
	if (gizmo_layout::isSizeHandle(handle)) {
		if (auto* handles = toast::gizmo::nodeHandlesFor(node)) {
			if (const char* name = handles->field(node, static_cast<i8>(handle)); name != nullptr) {
				return node.info()->getField(name);
			}
		}
		return nullptr;
	}

	switch (tool) {
		case GizmoTool::translate:
		case GizmoTool::volume_faces: return node.info()->getField("world_position");
		case GizmoTool::rotate: return node.info()->getField("world_rotation");
		case GizmoTool::scale: return node.info()->getField("world_scale");
		default: return nullptr;
	}
}

/**
 * @brief Measures the angle of the mouse around a hinge, for size handles that set an angle
 * @param ray       Mouse ray
 * @param origin    Hinge position
 * @param rotation  Hinge rotation; the angle is in its local XY plane, 0 along local X
 * @param fallback  Returned when the ray misses the plane
 * @return Degrees
 */
static auto hingeRayAngle(const Ray& ray, const glm::vec3& origin, const glm::quat& rotation, float fallback) -> float {
	const auto hit_t = rayPlaneIntersect(ray, origin, rotation * glm::vec3(0.0f, 0.0f, 1.0f));
	if (not hit_t.has_value()) {
		return fallback;
	}
	const glm::vec3 hit = ray.origin + (ray.direction * (*hit_t)) - origin;
	return glm::degrees(
	    std::atan2(glm::dot(hit, rotation * glm::vec3(0.0f, 1.0f, 0.0f)), glm::dot(hit, rotation * glm::vec3(1.0f, 0.0f, 0.0f)))
	);
}

Workspace::Workspace(UID handle, EmptyTag) : m_handle(handle) {
	m_editor_camera.position = {0.0f, -10.0f, 10.0f};
	eventSubscriptions();
}

Workspace::Workspace(std::string_view type, UID handle) : m_handle(handle) {
	ZoneScoped;
	m_editor_camera.position = {0.0f, -10.0f, 10.0f};
	eventSubscriptions();

	Box node = this->nodeAllocation(type);
	node->propagateCallTick(node->info(), TickFunctionList::load);

	generateUid(node);
	node->m_parent = {};
	node->changeNodeState(NodeState::root);
	node->m_type = NodeType::world_root;
	node->m_inherited_enabled = true;
	node->m_name = stripNamespace(node->info()->type);

	// set before init so scripts can find root from init begin onEnable
	m_root_node = node;

	node->propagateCallTick(node->info(), TickFunctionList::init);
	node->propagateCallTick(node->info(), TickFunctionList::begin);
	node->m_local_enabled = true;
	node->propagateEnable();

	initializeHistory(true, false);
	TOAST_INFO("World", "Created new workspace");
}

Workspace::Workspace(UID uid) : m_handle(uid) {
	ZoneScoped;
	m_editor_camera.position = {0.0f, -10.0f, 10.0f};
	eventSubscriptions();

	auto file = assets::load<assets::Prefab>(uid);
	if (not file.hasValue()) {
		TOAST_ERROR("World", "Couldn't open Node file {}", uid);
		return;
	}

	initFromPrefab(file);
	if (m_root_node.exists()) {
		initializeHistory(true, true);
		TOAST_INFO("World", "Opened workspace from {}", uid);
	}
}

Workspace::Workspace(UID uid, std::string_view source_uri) : m_handle(uid) {
	ZoneScoped;
	m_editor_camera.position = {0.0f, -10.0f, 10.0f};
	eventSubscriptions();

	auto bytes = assets::tryLoadBytes(source_uri);
	if (not bytes.has_value()) {
		TOAST_ERROR("World", "Couldn't open workspace source file {}", source_uri);
		return;
	}

	// the vector constructor would load it as .tbnode instead of .tnode
	VectorStreamBuf buffer(*bytes);
	std::istream autosave(&buffer);
	m_owned_source_prefab = std::make_unique<assets::Prefab>(autosave);
	assets::Handle<assets::Prefab> file(m_owned_source_prefab.get(), uid, "");
	initFromPrefab(file);
	if (m_root_node.exists()) {
		initializeHistory(true, false);
		TOAST_INFO("World", "Opened workspace {} from {}", uid, source_uri);
	}
}

Workspace::Workspace(UID handle, const assets::Prefab& tree, std::string_view root_name, std::string_view source_path)
    : m_handle(handle) {
	ZoneScoped;
	m_editor_camera.position = {0.0f, -10.0f, 10.0f};
	eventSubscriptions();

	if (!restoreHistorySnapshot(tree) || !m_root_node.exists()) {
		TOAST_ERROR("World", "Could not restore workspace {}", handle);
		return;
	}
	if (!root_name.empty()) {
		m_root_node->m_name = std::string(root_name);
	}
	// the snapshot doesn't carry the root's link to its scene file. A scene opened from an asset has that
	// asset's uid as its handle, so relink it; without this the Prefab field went blank after a reload and
	// a later Play showed "(missing)"
	const UID linked = m_root_node->m_source_prefab.uid();
	const bool is_scene_asset = !assets::typeOf(m_handle).empty();
	if (linked == m_handle || (linked.data() == 0 && (is_scene_asset || !source_path.empty()))) {
		m_root_node->m_source_prefab = assets::Handle<assets::Prefab>(nullptr, m_handle, std::string(source_path));
	}
	initializeHistory(true, false);
	TOAST_INFO("World", "Restored workspace {}", handle);
}

auto Workspace::snapshotBytes() -> std::vector<u8> {
	if (!m_root_node.exists()) {
		return {};
	}
	const editor::CaptureScope capture(*this);
	INodeOwner::updateTransforms(*m_root_node);
	return assets::Prefab(*m_root_node, m_handle, assets::Prefab::Purpose::editor_snapshot).toBinary();
}

void Workspace::initFromPrefab(const assets::Handle<assets::Prefab>& file) {
	ZoneScoped;
	INodeOwner::InstantiateContext ctx;
	ctx.resolver = [](toast::UID id) { return assets::load<assets::Prefab>(id); };
	Box<Node> node = instantiate(file, ctx);
	if (not node.exists()) {
		TOAST_ERROR("World", "Failed to instantiate node {}", m_handle);
		return;
	}
	// node->propagateCallTick(node->info(), TickFunctionList::load);

	if (node->uid().data() == 0) {
		generateUid(node);
	}
	node->m_parent = {};
	node->changeNodeState(NodeState::root);
	node->m_type = NodeType::world_root;
	if (node->m_source_prefab.uid() == m_handle) {
		node->m_source_prefab = assets::Handle<assets::Prefab>(nullptr, m_handle, file.path());
	}
	node->m_inherited_enabled = true;

	// set before init so scripts can find root from init begin onEnable
	m_root_node = node;

	node->propagateCallTick(node->info(), TickFunctionList::init);
	node->propagateCallTick(node->info(), TickFunctionList::begin);
	node->m_local_enabled = true;
	node->propagateEnable();
}

void Workspace::initializeHistory(bool available, bool initially_saved) {
	m_history = std::make_unique<WorkspaceHistory>(
	    m_handle.data(),
	    [this] {
		    const editor::CaptureScope capture(*this);
		    INodeOwner::updateTransforms(*m_root_node);
		    return assets::Prefab(*m_root_node, m_handle, assets::Prefab::Purpose::editor_snapshot);
	    },
	    [this](const assets::Prefab& snapshot) { return restoreHistorySnapshot(snapshot); },
	    available,
	    initially_saved
	);
}

void Workspace::preparePrefabReload(UID uid) {
	m_prefab_reloads.clear();
	if (!m_root_node.exists()) {
		return;
	}
	if (m_history) {
		m_history->commit();
	}
	// phase 1 of a prefab hot reload, run before the asset is replaced.
	// close any open history step so the reload isn't folded into it, and
	// bake transforms so the references below hold current values

	const editor::CaptureScope capture(*this);
	updateTransforms(*m_root_node);
	// does this instance depend on the reloaded prefab? true if it or any
	// descendant comes from it, or if its source prefab inherits from it
	// somewhere up the base chain (followed through each prefab's first
	// node's m_source_prefab; `seen` stops cycles)
	auto depends = [&](this auto&& self, const Node& node) -> bool {
		if (node.sourcePrefab().uid() == uid) {
			return true;
		}
		if (std::ranges::any_of(node.children(), [&](const auto& child) { return self(*child); })) {
			return true;
		}
		auto source = node.sourcePrefab();
		std::unordered_set<uint64_t> seen;
		while (source.hasValue() && !source->nodes.empty() && seen.insert(source.uid().data()).second) {
			auto base = source->nodes.front().find("m_source_prefab");
			if (!base) {
				break;
			}
			const UID base_uid = base->as<UID>();
			if (base_uid == uid) {
				return true;
			}
			source = assets::load<assets::Prefab>(base_uid);
		}
		return false;
	};
	// walk down to the outermost affected instance roots and record each as
	// an instance_copy prefab: its overrides against the source. position,
	// rotation and scale are forced in even when they match the source, so
	// the instance stays put if the prefab's own root transform changed.
	// we don't descend into an instance; the whole instance is rebuilt
	auto visit = [&](auto&& self, Node& node) -> void {
		for (auto& child : node.m_children) {
			if (child->isInstanceRoot()) {
				if (!depends(*child)) {
					continue;
				}
				assets::Prefab reference(*child, UID(0), assets::Prefab::Purpose::instance_copy);
				if (reference.nodes.empty()) {
					continue;
				}
				for (const auto* const name : {"position", "rotation", "scale"}) {
					if (const auto* field = child->info()->getField(name); field && !reference.nodes[0].find(name)) {
						reference.nodes[0].fields.push_back({std::string(name), field->value_type, field->is_array, field->get(&*child)});
					}
				}
				m_prefab_reloads.push_back({child, std::move(reference)});
			} else {
				self(self, *child);
			}
		}
	};
	visit(visit, *m_root_node);
}

void Workspace::finishPrefabReload() {
	if (m_prefab_reloads.empty()) {
		return;
	}
	// phase 2, after the prefab asset changed. each recorded instance is
	// re-instantiated from its reference (new prefab + old overrides) and
	// the fresh tree is merged into the live one node by node, matched by
	// uid. the point is to keep the live Node objects where we can, so
	// every Box<Node> elsewhere (selection, other nodes' fields, scripts)
	// still points at something valid.
	//
	// `remap` maps a dead node's rid to its replacement; `retired` is what
	// gets destroyed at the end, after references are repaired
	std::unordered_map<size_t, Box<Node>> remap;
	std::vector<Box<Node>> retired;
	// same type: shut the live node down, copy every settable field and the
	// prefab bookkeeping from the incoming node, reload scripts and copy
	// script vars, then recurse into children matched by uid. children only
	// in the new tree are adopted, ones only in the old tree are retired.
	// a changed type can't be patched in place, so the incoming node simply
	// replaces the live one
	auto reconcile = [&](this auto&& self, Box<Node> current, Box<Node> incoming) -> Box<Node> {
		if (current->info()->type != incoming->info()->type) {
			remap[current.rid()] = incoming;
			retired.push_back(current);
			return incoming;
		}
		remap[incoming.rid()] = current;
		current->callTick(current->info(), TickFunctionList::on_disable);
		current->callTick(current->info(), TickFunctionList::end);
		current->callTick(current->info(), TickFunctionList::destroy);
		current->m_listener.reset();
		current->info()->forEachBaseType([&](const NodeInfo& level) {
			for (const auto& field : level.all_fields) {
				if (!field.set || field.name == "m_parent" || field.name == "m_uid" || field.hasAttribute("NoSerialize") ||
				    field.hasAttribute("ReadOnly")) {
					continue;
				}
				const auto value = field.get(&*incoming);
				if (const auto* box = std::any_cast<Box<Node>>(&value); box && !box->exists()) {
					continue;
				}
				field.set(&*current, value);
			}
		});
		current->m_name = incoming->m_name;
		current->m_source_prefab = incoming->m_source_prefab;
		current->m_unresolved_chunk = incoming->m_unresolved_chunk;
		current->m_recursive_prefab = incoming->m_recursive_prefab;
		current->m_messages = incoming->m_messages;
		current->m_prefab_interior = incoming->m_prefab_interior;
		current->reloadScripts();
		{
			{
				for (size_t i = 0; i < scripting::scriptInstanceCount(*incoming); ++i) {
					if (const auto* schema = scripting::scriptInstanceSchema(*incoming, i)) {
						schema->forEach([&](const scripting::LuaVarDesc& d) {
							scripting::setScriptVar(*current, i, d.path, scripting::getScriptVar(*incoming, i, d.path));
						});
					}
				}
			}
		}
		std::vector<Box<Node>> old_children = std::move(current->m_children);
		for (auto& child : incoming->m_children) {
			auto previous =
			    std::ranges::find_if(old_children, [&](const auto& old) { return old.exists() && old->uid() == child->uid(); });
			Box<Node> adopted = child;
			if (previous != old_children.end()) {
				adopted = self(*previous, child);
				*previous = {};
			}
			adopted->m_parent = current;
			current->m_children.push_back(adopted);
		}
		for (auto& child : old_children) {
			if (child.exists()) {
				retired.push_back(child);
			}
		}
		incoming->m_children.clear();
		retired.push_back(incoming);
		return current;
	};
	// rebuild each instance under its parent's prefab context (so nested
	// instance overrides resolve) and swap the reconciled root into the
	// same child slot, keeping sibling order
	for (auto& pending : m_prefab_reloads) {
		if (!pending.node.exists() || !pending.node->m_parent.exists()) {
			continue;
		}
		auto parent = pending.node->m_parent;
		InstantiateContext context;
		context.resolver = [](UID id) { return assets::load<assets::Prefab>(id); };
		seedPrefabContext(context, &*parent);
		assets::Handle<assets::Prefab> handle(&pending.reference, UID(0), "");
		Box<Node> incoming = instantiate(handle, context);
		if (!incoming.exists()) {
			continue;
		}
		auto slot = std::ranges::find(parent->m_children, pending.node);
		if (slot == parent->m_children.end()) {
			destroyOwnedTree(incoming);
			continue;
		}
		*slot = reconcile(pending.node, incoming);
		(*slot)->m_parent = parent;
		(*slot)->m_type = NodeType::root;
		(*slot)->changeNodeState(parent->m_state);
		(*slot)->m_inherited_enabled = parent->enabled();
	}
	// repair every node reference in the whole workspace, reflected fields
	// and script vars both, single boxes and arrays, through `remap`. this
	// has to happen before the retired nodes are destroyed
	auto repair_value = [&](std::any& value) -> bool {
		auto repair = [&](Box<Node>& box) {
			if (auto it = remap.find(box.rid()); it != remap.end()) {
				box = it->second;
				return true;
			}
			return false;
		};
		if (auto* box = std::any_cast<Box<Node>>(&value)) {
			return repair(*box);
		}
		if (auto* boxes = std::any_cast<std::vector<Box<Node>>>(&value)) {
			bool changed = false;
			for (auto& box : *boxes) {
				changed = repair(box) || changed;
			}
			return changed;
		}
		return false;
	};
	auto repair_tree = [&](this auto&& self, Node& node) -> void {
		node.info()->forEachBaseType([&](const NodeInfo& level) {
			for (const auto& field : level.all_fields) {
				if (!field.set) {
					continue;
				}
				auto value = field.get(&node);
				if (repair_value(value)) {
					field.set(&node, value);
				}
			}
		});
		{
			for (size_t i = 0; i < scripting::scriptInstanceCount(node); ++i) {
				if (const auto* schema = scripting::scriptInstanceSchema(node, i)) {
					schema->forEach([&](const scripting::LuaVarDesc& d) {
						auto value = scripting::getScriptVar(node, i, d.path);
						if (repair_value(value)) {
							scripting::setScriptVar(node, i, d.path, value);
						}
					});
				}
			}
		}
		for (auto& child : node.m_children) {
			self(*child);
		}
	};
	repair_tree(*m_root_node);
	if (auto it = remap.find(m_focused_node.rid()); it != remap.end()) {
		m_focused_node = it->second;
	}
	// destroy what's left over, then restart the rebuilt instances: load,
	// init, begin and enable, mirroring a fresh spawn. reconcile() already
	// ran on_disable/end/destroy on the nodes it kept
	for (auto& node : retired) {
		destroyOwnedTree(node);
	}
	for (auto& pending : m_prefab_reloads) {
		Box<Node> root = pending.node;
		if (auto it = remap.find(root.rid()); it != remap.end()) {
			root = it->second;
		}
		if (!root.exists()) {
			continue;
		}
		root->propagateCallTick(root->info(), TickFunctionList::load);
		root->propagateCallTick(root->info(), TickFunctionList::init);
		root->propagateCallTick(root->info(), TickFunctionList::begin);
		root->propagateEnable();
	}
	m_prefab_reloads.clear();
	updateTransforms(*m_root_node);
	applyActiveCamera();
	event::send<event::RequestHierarchyUpdate>();
}

void Workspace::destroyOwnedTree(Box<Node>& root) {
	ZoneScoped;
	if (!root.exists()) {
		return;
	}

	root->propagateCallTick(root->info(), TickFunctionList::on_disable);
	root->propagateCallTick(root->info(), TickFunctionList::end);
	root->propagateCallTick(root->info(), TickFunctionList::destroy);

	// lifecycle first, on the intact tree, so scripts can still walk it in
	// their end/destroy callbacks. then flatten the tree into raw pointers
	// and drop the root box before freeing anything. each node is unlinked,
	// freed through its type's destroy hook and its control block released;
	// reapTombstones then frees blocks nobody else references
	std::vector<Node*> victims;
	auto collect = [&victims](this auto&& self, Node& n) -> void {
		victims.push_back(&n);
		for (auto& child : n.m_children) {
			self(*child);
		}
	};
	collect(*root);
	root = {};

	for (Node* victim : victims) {
		_detail::ControlBox* control = _detail::ControlBox::get(victim);
		const NodeInfo* info = victim->info();
		victim->m_parent = {};
		victim->m_children.clear();
		victim->m_listener.reset();
		if (info && info->destroy) {
			info->destroy(victim);
		} else {
			delete victim;
		}
		releaseNode(*control);
	}
	reapTombstones();
}

auto Workspace::duplicateNode(Box<Node> src, Box<Node> par, bool after_source) -> Box<Node> {
	ZoneScoped;
	// round-trip through a prefab: serialize the subtree, instantiate it
	// under the new parent's context, then give every node a fresh uid so
	// the copy doesn't collide with the source. the name gets a unique
	// suffix among its new siblings. it lands right after the source or at
	// the end, and runs init/begin/enable like any new node
	std::optional<editor::CaptureScope> capture(std::in_place, *this);
	assets::Prefab prefab(*src, UID(0), assets::Prefab::Purpose::instance_copy);
	capture.reset();
	assets::Handle<assets::Prefab> handle(&prefab, toast::UID(0), "");

	InstantiateContext ctx;
	ctx.resolver = [](toast::UID id) { return assets::load<assets::Prefab>(id); };
	seedPrefabContext(ctx, &*par);
	Box<Node> copy = instantiate(handle, ctx);
	if (not copy.exists()) {
		TOAST_WARN("World", "Duplicate: instantiation failed");
		return {};
	}

	auto regen = [&](auto& self, Box<Node>& node) -> void {
		INodeOwner::generateUid(node);
		for (auto& child : node->m_children) {
			self(self, child);
		}
	};
	regen(regen, copy);
	copy->m_name = uniqueChildName(*par, copy->name());

	copy->m_parent = par;
	auto& siblings = par->m_children;
	auto source_at = std::ranges::find(siblings, src);
	if (after_source && source_at != siblings.end()) {
		siblings.insert(source_at + 1, copy);
	} else {
		siblings.emplace_back(copy);
	}
	copy->m_state = par->m_state;
	copy->m_type = copy->isInstanceRoot() ? NodeType::root : NodeType::child;
	copy->m_inherited_enabled = par->enabled();

	copy->propagateCallTick(copy->info(), TickFunctionList::init);
	copy->propagateCallTick(copy->info(), TickFunctionList::begin);
	copy->enabled(true);
	return copy;
}

auto Workspace::retypeNode(Box<Node>& target, std::string_view type, bool keep_fields) -> Box<Node> {
	ZoneScoped;
	auto parent = target->parentInternal();

	// change a node's type in place: allocate the new type, carry over
	// identity (uid, name, state, script group) and, if asked, every field
	// both types share by name and type. children move across as they are,
	// and the new node takes the old one's slot among its siblings (or the
	// root). the old node is then shut down and freed without touching the
	// children it no longer has. note it frees the node directly, so any
	// other Box<Node> pointing at it goes stale
	Box<Node> fresh = nodeAllocation(type);

	fresh->m_uid = target->m_uid;
	fresh->m_name = target->m_name;
	fresh->m_state = target->m_state;
	fresh->m_type = target->m_type;
	fresh->m_inherited_enabled = target->m_inherited_enabled;
	fresh->m_script_group = target->m_script_group;

	if (keep_fields) {
		target->info()->forEachBaseType([&](const NodeInfo& level) {
			for (const auto& f : level.all_fields) {
				if (f.name == "m_uid" || f.name == "m_parent" || f.name == "m_source_prefab" || !f.get || f.hasAttribute("ReadOnly") ||
				    f.hasAttribute("NoSerialize")) {
					continue;
				}
				const FieldInfo* destination = fresh->info()->getField(f.name);
				if (destination != nullptr && destination->set && destination->value_type == f.value_type &&
				    destination->is_array == f.is_array) {
					destination->set(&*fresh, f.get(&*target));
				}
			}
		});
		fresh->loadScripts();
	}

	for (auto& child : target->m_children) {
		child->m_parent = fresh;
		fresh->m_children.push_back(std::move(child));
	}
	target->m_children.clear();

	fresh->m_parent = parent;
	if (parent.exists()) {
		auto& siblings = parent->m_children;
		auto it = std::ranges::find(siblings, target);
		if (it != siblings.end()) {
			*it = fresh;
		}
	} else if (m_root_node == target) {
		m_root_node = fresh;
	}

	target->callTick(target->info(), TickFunctionList::on_disable);
	target->callTick(target->info(), TickFunctionList::end);
	target->callTick(target->info(), TickFunctionList::destroy);
	Node* old_raw = &*target;
	_detail::ControlBox* old_ctrl = _detail::ControlBox::get(old_raw);
	const NodeInfo* old_info = old_raw->info();
	old_raw->m_parent = {};
	old_raw->m_listener.reset();
	target = {};

	if (old_info && old_info->destroy) {
		old_info->destroy(old_raw);
	} else {
		delete old_raw;
	}
	releaseNode(*old_ctrl);
	reapTombstones();

	fresh->callTick(fresh->info(), TickFunctionList::init);
	fresh->callTick(fresh->info(), TickFunctionList::begin);
	fresh->enabled(true);
	return fresh;
}

auto Workspace::promoteNode(Box<Node>& target, std::string_view path) -> Box<Node> {
	ZoneScoped;
	auto parent = target->parentInternal();

	std::optional<editor::CaptureScope> capture(std::in_place, *this);
	// prefab saved at the origin and the scene keeps the transform as override
	auto* target_3d = reflect_cast<Node3D>(&*target);
	std::optional<std::tuple<glm::vec3, glm::quat, glm::vec3>> placement;
	if (target_3d) {
		placement.emplace(target_3d->position, target_3d->rotation, target_3d->scale);
		target_3d->position = glm::vec3(0.0f);
		target_3d->rotation = glm::quat(1.0f, 0.0f, 0.0f, 0.0f);
		target_3d->scale = glm::vec3(1.0f);
	}

	// save the subtree as a new prefab file, delete the original, then
	// spawn an instance of the new file in the same parent and put the
	// transform back on the instance as an override. the spawn lands at the
	// end of the parent's children, so it's moved back into the original slot
	assets::Prefab prefab(*target);
	capture.reset();
	auto bytes = prefab.serialize(assets::SaveMode::editor);
	assets::saveBytes(path, bytes);

	const auto slot = std::ranges::find(parent->m_children, target) - parent->m_children.begin();
	std::erase(parent->m_children, target);
	destroyOwnedTree(target);

	auto uid = assets::resolveURI(path);
	if (uid.has_value()) {
		assets::replacePrefab(*uid, prefab);
		Box<Node> spawned = requestRuntimeSpawn(parent, *uid);
		if (auto* spawned_3d = spawned.exists() ? reflect_cast<Node3D>(&*spawned) : nullptr; spawned_3d && placement) {
			std::tie(spawned_3d->position, spawned_3d->rotation, spawned_3d->scale) = *placement;
		}
		auto& siblings = parent->m_children;
		if (auto it = std::ranges::find(siblings, spawned); it != siblings.end() && slot < it - siblings.begin()) {
			std::rotate(siblings.begin() + slot, it, it + 1);
		}
		// the engine only sends HierarchyChanged, which the Hierarchy panel doesn't listen to
		event::send<event::RequestHierarchyUpdate>();
		return spawned;
	}
	TOAST_WARN("World", "Promote: couldn't resolve UID for {}", path);
	event::send<event::RequestHierarchyUpdate>();
	return {};
}

auto Workspace::restoreHistorySnapshot(const assets::Prefab& snapshot) -> bool {
	ZoneScoped;

	// undo/redo rebuilds the whole tree: instantiate the snapshot as a new
	// root and start it up fully before touching the old one, so a failed
	// restore leaves the workspace as it was. then swap roots, destroy the
	// old tree and re-find the focused node by uid (the Box is dead). the
	// snapshot is kept alive as m_owned_source_prefab because the new
	// nodes' handles point into it. multi-selection is not carried over
	auto owned_snapshot = std::make_unique<assets::Prefab>(snapshot);
	assets::Handle<assets::Prefab> handle(owned_snapshot.get(), toast::UID(0), "");
	INodeOwner::InstantiateContext context;
	context.resolver = [](toast::UID id) { return assets::load<assets::Prefab>(id); };
	seedPrefabContext(context);
	Box<Node> replacement = instantiate(handle, context);
	if (!replacement.exists()) {
		TOAST_WARN("World", "Could not restore workspace history snapshot");
		return false;
	}

	const UID focused_uid = m_focused_node.exists() ? m_focused_node->uid() : UID {};
	// the snapshot is instantiated from a uid-0 handle, so the new root lost its link to the scene file and
	// the Prefab field went blank after an undo. Keep the old root's link, by uid and path only: the old
	// handle may point into the snapshot buffer freed below
	if (m_root_node.exists() && replacement->m_source_prefab.uid().data() == 0 && m_root_node->m_source_prefab.uid().data() != 0) {
		replacement->m_source_prefab = assets::Handle<assets::Prefab>(
		    nullptr, m_root_node->m_source_prefab.uid(), std::string(m_root_node->m_source_prefab.path())
		);
	}
	replacement->m_parent = {};
	replacement->changeNodeState(NodeState::root);
	replacement->m_type = NodeType::world_root;
	replacement->m_inherited_enabled = true;
	replacement->propagateCallTick(replacement->info(), TickFunctionList::init);
	replacement->propagateCallTick(replacement->info(), TickFunctionList::begin);
	replacement->propagateEnable();

	m_focused_node = {};
	destroyOwnedTree(m_root_node);
	m_owned_source_prefab = std::move(owned_snapshot);
	m_root_node = replacement;
	if (focused_uid.data() != 0) {
		m_focused_node = findFrom(m_root_node, focused_uid);
	}
	applyActiveCamera();
	event::send<event::RequestHierarchyUpdate>();
	return true;
}

void Workspace::inheritEditorCamera(const Workspace& source) {
	m_editor_camera_controller.copyViewFrom(source.m_editor_camera_controller);
	m_editor_camera_controller.tick(0.0f, &m_editor_camera);
}

void Workspace::applyActiveCamera() {
	if (!isActiveWorkspace()) {
		return;
	}
	if (auto* viewport = toast::services::get<editor::IViewport>()) {
		viewport->setCameraOverride(m_game_camera ? nullptr : &m_editor_camera);
	}
}

auto Workspace::viewportCamera() -> std::optional<editor::CameraView> {
	const auto* viewport = toast::services::get<editor::IViewport>();
	return viewport != nullptr ? viewport->activeCamera() : std::nullopt;
}

auto Workspace::viewportSize() -> glm::vec2 {
	const auto* viewport = toast::services::get<editor::IViewport>();
	return viewport != nullptr ? viewport->size() : glm::vec2(0.0f);
}

Workspace::~Workspace() {
	ZoneScoped;
	// extension tools drop what they hold of this workspace while it still exists
	if (auto* host = editor::WorkspaceHost::current()) {
		for (editor::IWorkspaceTool* tool : *host->tools()) {
			tool->cancel(access());
			tool->closing(access());
		}
	}
	if (!m_root_node.exists()) {
		return;
	}

	if (isActiveWorkspace()) {
		if (auto* viewport = toast::services::get<editor::IViewport>()) {
			viewport->setCameraOverride(nullptr);
		}
	}
	m_root_node->propagateCallTick(m_root_node->info(), TickFunctionList::on_disable);
	m_root_node->propagateCallTick(m_root_node->info(), TickFunctionList::end);
	m_root_node->propagateCallTick(m_root_node->info(), TickFunctionList::destroy);

	// same teardown as destroyOwnedTree(), inlined because it also clears
	// the focus and runs while the object is half destroyed
	std::vector<Node*> victims;
	auto collect = [&victims](this auto&& self, Node& n) -> void {
		victims.push_back(&n);
		for (auto& c : n.m_children) {
			self(*c);
		}
	};
	collect(*m_root_node);
	m_root_node = {};
	m_focused_node = {};

	for (Node* victim : victims) {
		_detail::ControlBox* control = _detail::ControlBox::get(victim);
		const NodeInfo* info = victim->info();
		victim->m_parent = {};
		victim->m_children.clear();
		victim->m_listener.reset();
		if (info && info->destroy) {
			info->destroy(victim);
		} else {
			delete victim;
		}
		releaseNode(*control);
	}
	reapTombstones();
}

auto Workspace::name() -> std::string {
	if (!m_root_node.exists()) {
		return "";
	}
	return std::string {m_root_node->name()};
}

void Workspace::registerDependency(Node& from, Node& to) {
	// TODO:
	// TOAST_NOT_IMPLEMENTED;
}

void Workspace::unregisterDependency(Node& from, Node& to) { }

auto Workspace::isActiveWorkspace() const noexcept -> bool {
	return m_handle.data() == activeHandle().data();
}

auto Workspace::participatesIn(NodeOwnerParticipation use) const noexcept -> bool {
	return use == NodeOwnerParticipation::render && isActiveWorkspace();
}

auto Workspace::receivesEvents() const noexcept -> bool {
	// only true when a play workspace doesnt exist
	// this is still a bit iffy but it's the best fix i could think for
	// the clanker wanted me to rewrite the entire backend for the events
	return !PlayWorkspace::exists();
}

auto Workspace::findFrom(const Node& origin, std::string_view query) -> Box<Node> {
	// same query syntax as the World, so a script's paths work the same in edit, Play and the shipped game
	// a workspace has one tree: `world` and `root` both start at its root, and it has no global trees
	const NodeQuery pq = parseNodeQuery(query);
	if (not pq.valid) {
		TOAST_ERROR("World", "Invalid node query \"{}\"", query);
		return {};
	}
	if (pq.root == NodeQuery::Root::global && pq.segments.empty()) {
		TOAST_ERROR("World", "find(\"global\") is ambiguous; use search(\"global\") to list global nodes");
		return {};
	}

	// scripts on other threads look up while the tree changes
	const TreeReadLock lock(this);
	std::vector<Node*> origins;
	switch (pq.root) {
		case NodeQuery::Root::self: origins.push_back(const_cast<Node*>(&origin)); break;
		case NodeQuery::Root::tree_root:
		case NodeQuery::Root::scene_root: {
			Box<Node> root = m_root_node.exists() ? m_root_node : origin.rootUnlocked();
			if (root.exists()) {
				origins.push_back(&*root);
			}
			break;
		}
		case NodeQuery::Root::global: break;
	}

	if (pq.segments.empty()) {
		return origins.empty() ? Box<Node> {} : origins.front()->box();
	}
	return findPath(origins, pq.segments);
}

auto Workspace::findFrom(const Node& origin, const UID& uid) -> Box<Node> {
	const TreeReadLock lock(this);
	auto search = [target = uid.data()](this auto&& self, const Node& node) -> Box<Node> {
		if (node.m_uid.data() == target) {
			return node.box();
		}
		for (const auto& c : node.m_children) {
			if (auto found = self(*c); found.exists()) {
				return found;
			}
		}
		return {};
	};

	return search(origin);
}

auto Workspace::searchFrom(const Node& origin, std::string_view query) -> std::vector<Box<Node>> {
	const NodeQuery pq = parseNodeQuery(query);
	if (not pq.valid) {
		TOAST_ERROR("World", "Invalid node query \"{}\"", query);
		return {};
	}

	std::vector<Box<Node>> out;
	const TreeReadLock lock(this);
	std::vector<Node*> origins;
	switch (pq.root) {
		case NodeQuery::Root::self: origins.push_back(const_cast<Node*>(&origin)); break;
		case NodeQuery::Root::tree_root:
		case NodeQuery::Root::scene_root: {
			Box<Node> root = m_root_node.exists() ? m_root_node : origin.rootUnlocked();
			if (root.exists()) {
				origins.push_back(&*root);
			}
			break;
		}
		case NodeQuery::Root::global: break;    // no global trees in a workspace
	}

	if (pq.segments.empty()) {
		for (Node* o : origins) {
			out.emplace_back(o->box());
		}
		return out;
	}
	searchPath(origins, pq.segments, out);
	return out;
}

auto Workspace::gizmoOrigin() const -> glm::vec3 {
	auto node3d = m_focused_node.as<Node3D>();
	if (!node3d.exists()) {
		return glm::vec3(0.0f);
	}
	node3d->syncTransform();
	if (m_gizmo_tool == GizmoTool::volume_faces) {
		if (auto* handles = toast::gizmo::nodeHandlesFor(*node3d)) {
			if (const auto pivot = handles->pivot(*node3d)) {
				return {node3d->getWorldTransform() * glm::vec4(*pivot, 1.0f)};
			}
		}
	}
	return node3d->world_position;
}

auto Workspace::gizmoOrientation() const -> glm::quat {
	if (m_world_space) {
		return {1.0f, 0.0f, 0.0f, 0.0f};
	}
	auto node3d = m_focused_node.as<Node3D>();
	if (!node3d.exists()) {
		return {1.0f, 0.0f, 0.0f, 0.0f};
	}
	node3d->syncTransform();
	return node3d->world_rotation;
}

auto Workspace::gizmoScale() const -> float {
	const std::optional<editor::CameraView> camera = viewportCamera();
	if (!camera.has_value()) {
		return 1.0f;
	}
	// one gizmo unit is gizmo.size_px pixels, at whatever distance the gizmo
	// is, so turn pixels into meters at the gizmo (this covers orthographic
	// too, where a pixel's size depends on the ortho height, not distance)
	const glm::vec3 origin = gizmoOrigin();
	const float world_per_px = gizmoProjection(*camera, viewportSize(), origin).world_per_px;
	if (world_per_px > 0.0f) {
		return std::clamp(editorParams().gizmo_size_px, 10.0f, 1000.0f) * world_per_px;
	}
	// no viewport size yet: a fraction of the distance, or of what an orthographic camera sees
	const float reach =
	    camera->projection == editor::Projection::orthographic ? camera->ortho_height : glm::distance(camera->position, origin);
	return gizmo_layout::k_screen_size * reach;
}

auto Workspace::collectSizeHandles() const -> std::pair<std::array<SizeHandlePoint, k_max_size_handles>, uint32_t> {
	std::array<SizeHandlePoint, k_max_size_handles> out {};
	uint32_t count = 0;

	auto node3d = m_focused_node.as<Node3D>();
	if (not node3d.exists()) {
		return {out, 0};
	}
	node3d->syncTransform();

	auto* handles = toast::gizmo::nodeHandlesFor(*node3d);
	if (handles == nullptr) {
		return {out, 0};
	}
	const glm::mat4& world = node3d->getWorldTransform();
	std::array<toast::gizmo::SizeHandle, toast::gizmo::k_max_size_handles> dots {};
	const uint32_t dot_count = handles->collect(*node3d, dots);
	for (uint32_t i = 0; i < dot_count && count < k_max_size_handles; ++i) {
		out[count++] = SizeHandlePoint {
		  .world_position = glm::vec3(world * glm::vec4(dots[i].local, 1.0f)), .handle = static_cast<GizmoHandle>(dots[i].handle)
		};
	}
	return {out, count};
}

auto Workspace::gizmoSnapping(const SnapSetting& setting) const -> bool {
	return gizmo_drag::effectiveSnapping(setting.enabled, m_gizmo_drag != GizmoHandle::none && m_ctrl_held);
}

void Workspace::gizmoSetModifiers(bool shift, bool ctrl) {
	if (shift == m_shift_held && ctrl == m_ctrl_held) {
		return;
	}
	m_shift_held = shift;
	m_ctrl_held = ctrl;
	if (m_gizmo_drag == GizmoHandle::none) {
		return;
	}
	// re-anchor the precision cursor where it is now, so Shift never makes
	// the node jump, then redo the drag so a Ctrl snap flip shows at once
	m_gizmo_drag_cursor.setPrecise(m_shift_held, std::clamp(editorParams().gizmo_precision_factor, 0.01f, 1.0f));
	gizmoUpdateDrag();
}

void Workspace::gizmoApplySizeDrag(float delta) {
	if (not gizmo_layout::isSizeHandle(m_gizmo_drag)) {
		return;
	}

	auto node3d = m_focused_node.as<Node3D>();
	if (not node3d.exists()) {
		return;
	}
	auto* handles = toast::gizmo::nodeHandlesFor(*node3d);
	if (handles == nullptr) {
		return;
	}

	toast::gizmo::SizeDrag step;
	step.delta = delta;
	const bool angular = handles->kind(*node3d, static_cast<i8>(m_gizmo_drag)) == toast::gizmo::DragKind::angle;
	const SnapSetting& snap = angular ? m_rotate_snap : m_translate_snap;
	step.snap = gizmoSnapping(snap) ? snap.value : 0.0f;
	step.start = m_gizmo_drag_start_size;
	step.start_position = m_gizmo_drag_start_local_pos;
	step.start_rotation = m_gizmo_drag_start_local_rot;
	handles->drag(*node3d, static_cast<i8>(m_gizmo_drag), step);
}

void Workspace::gizmoUpdateHover() {
	// mid-drag, the grabbed handle stays active regardless of what the cursor is over
	if (m_gizmo_drag != GizmoHandle::none) {
		return;
	}

	// transform handles first; size dots are only tested when no handle is
	// hit, so the gizmo wins where they overlap. a dot is hit when the ray
	// passes within its radius (perpendicular distance), nearest first
	const bool tool_has_gizmo = m_gizmo_tool == GizmoTool::translate || m_gizmo_tool == GizmoTool::rotate ||
	                            m_gizmo_tool == GizmoTool::scale || m_gizmo_tool == GizmoTool::volume_faces;
	if (not m_focused_node.as<Node3D>().exists()) {
		m_gizmo_hover = GizmoHandle::none;
		return;
	}

	const std::optional<editor::CameraView> camera = viewportCamera();
	if (!camera.has_value()) {
		m_gizmo_hover = GizmoHandle::none;
		return;
	}

	const glm::vec2 viewport_size = viewportSize();
	const Ray ray = editor::screenPointToRay(*camera, m_gizmo_mouse_pos, viewport_size);

	// transform handles are picked on screen, against the same gizmo_layout
	// numbers the builder draws with (gizmo_pick.cpp)
	const glm::vec3 origin = gizmoOrigin();
	const GizmoProjection projection = gizmoProjection(*camera, viewport_size, origin);
	m_gizmo_hover = tool_has_gizmo
	                    ? pickGizmoHandle(m_gizmo_tool, projection, origin, gizmoOrientation(), gizmoScale(), m_gizmo_mouse_pos)
	                    : GizmoHandle::none;

	if (m_gizmo_hover == GizmoHandle::none) {
		const auto [dots, count] = collectSizeHandles();
		const float radius = gizmo_layout::k_size_dot_hit_radius * gizmoScale();
		float nearest = std::numeric_limits<float>::max();

		for (uint32_t i = 0; i < count; ++i) {
			const glm::vec3 to_dot = dots[i].world_position - ray.origin;
			const float along = glm::dot(to_dot, ray.direction);
			if (along < 0.0f) {
				continue;
			}
			const float off_axis_squared = glm::dot(to_dot, to_dot) - (along * along);
			if (off_axis_squared <= radius * radius && along < nearest) {
				nearest = along;
				m_gizmo_hover = dots[i].handle;
			}
		}
	}
}

void Workspace::gizmoBeginDrag(GizmoHandle handle) {
	auto node3d = m_focused_node.as<Node3D>();
	const std::optional<editor::CameraView> camera = viewportCamera();
	if (not node3d.exists() || handle == GizmoHandle::none || !camera.has_value()) {
		return;
	}

	// every drag is computed from the start state, not incrementally, so
	// snapping and rounding never accumulate. record that state here
	m_gizmo_drag = handle;
	if (not gizmo_layout::isSizeHandle(handle)) {
		m_gizmo_last_handle = handle;
	}
	node3d->syncTransform();
	m_gizmo_drag_start_world_pos = node3d->world_position;
	m_gizmo_drag_start_rotation = node3d->world_rotation;
	m_gizmo_drag_start_scale = node3d->world_scale;
	m_gizmo_drag_current_factor = 1.0f;
	m_gizmo_drag_current_angle = 0.0f;
	m_gizmo_drag_swept_angle = 0.0f;
	m_gizmo_drag_start_local_pos = node3d->position;
	m_gizmo_drag_start_local_rot = node3d->rotation;
	m_gizmo_drag_start_size = glm::vec3(0.0f);
	// the drag follows its own cursor from here on: the real one, slowed
	// down while Shift is held (gizmo.precision_factor)
	m_gizmo_drag_cursor.begin(m_gizmo_mouse_pos);
	m_gizmo_drag_cursor.setPrecise(m_shift_held, std::clamp(editorParams().gizmo_precision_factor, 0.01f, 1.0f));
	m_gizmo_drag_start_mouse = m_gizmo_mouse_pos;

	if (gizmo_layout::isSizeHandle(handle)) {
		if (auto* handles = toast::gizmo::nodeHandlesFor(*node3d)) {
			m_gizmo_drag_start_size = handles->begin(*node3d, static_cast<i8>(handle));
		}
	}

	// undo snapshot must be taken now before anything moves
	if (const auto* field = gizmoField(m_gizmo_tool, handle, *m_focused_node); field && m_history) {
		std::string start = inspectorValue(*m_focused_node, *field);
		auto context = historyContext(
		    event::HistoryOperation::change_value, m_focused_node, std::format("{} changed", fieldLabel(*field)), start, start
		);
		if (m_history->beginAtomic(std::move(context))) {
			m_gizmo_history_start = std::move(start);
		}
	}

	const glm::vec3 origin = m_gizmo_drag_start_world_pos;
	const glm::quat orientation = gizmoOrientation();
	const bool is_axis = handle == GizmoHandle::axis_x || handle == GizmoHandle::axis_y || handle == GizmoHandle::axis_z;

	const glm::vec2 viewport_size = viewportSize();
	const Ray ray = editor::screenPointToRay(*camera, m_gizmo_mouse_pos, viewport_size);

	// then pick the constraint the mouse is projected onto for the rest of
	// the drag, and the anchor where the cursor first touched it:
	//   size handle, angle kind  -> hinge plane (node local Z), start angle
	//   size handle, length kind -> the node's local axis line
	//   rotate ring              -> ring plane, start angle in ringBasis
	//   rotate center (white)    -> the plane facing the camera, as a ring
	//   center                   -> plane facing the camera
	//   axis                     -> axis line
	//   plane square             -> that plane
	if (gizmo_layout::isSizeHandle(handle)) {
		if (auto* handles = toast::gizmo::nodeHandlesFor(*node3d);
		    handles != nullptr && handles->kind(*node3d, static_cast<i8>(handle)) == toast::gizmo::DragKind::angle) {
			m_gizmo_drag_axis = glm::normalize(node3d->world_rotation * glm::vec3(0.0f, 0.0f, 1.0f));
			m_gizmo_drag_plane_normal = m_gizmo_drag_axis;
			m_gizmo_drag_start_angle = hingeRayAngle(ray, origin, node3d->world_rotation, 0.0f);
			return;
		}

		glm::vec3 axis {0.0f};
		axis[gizmo_layout::sizeHandleAxis(handle)] = 1.0f;
		m_gizmo_drag_axis = glm::normalize(node3d->world_rotation * axis);

		const auto [_, t2] = closestPointsBetweenLines(ray.origin, ray.direction, origin, m_gizmo_drag_axis);
		m_gizmo_drag_anchor = origin + m_gizmo_drag_axis * t2;
		return;
	}

	// the white screen-space ring (rotate's center handle) turns around the
	// line from the gizmo to the camera; the drag is then the same as a ring's
	if (m_gizmo_tool == GizmoTool::rotate && (is_axis || handle == GizmoHandle::center)) {
		m_gizmo_drag_axis =
		    is_axis ? axisDirectionFor(handle, orientation) : -gizmoProjection(*camera, viewport_size, origin).view_dir;
		m_gizmo_drag_plane_normal = m_gizmo_drag_axis;

		const auto [basis_u, basis_v] = gizmo_layout::ringBasis(m_gizmo_drag_axis);

		auto hit_t = rayPlaneIntersect(ray, origin, m_gizmo_drag_plane_normal);
		const glm::vec3 hit = hit_t.has_value() ? (ray.origin + ray.direction * (*hit_t) - origin) : basis_u;
		m_gizmo_drag_start_angle = std::atan2(glm::dot(hit, basis_v), glm::dot(hit, basis_u));
		m_gizmo_drag_previous_angle = m_gizmo_drag_start_angle;
		return;
	}

	if (handle == GizmoHandle::center) {
		// facing the camera: towards it in perspective, against the view
		// direction in orthographic, where the camera position says nothing
		m_gizmo_drag_plane_normal = -gizmoProjection(*camera, viewport_size, origin).view_dir;
	} else if (is_axis) {
		m_gizmo_drag_axis = axisDirectionFor(handle, orientation);
	} else {
		switch (handle) {
			case GizmoHandle::plane_xy: m_gizmo_drag_plane_normal = orientation * glm::vec3(0, 0, 1); break;
			case GizmoHandle::plane_yz: m_gizmo_drag_plane_normal = orientation * glm::vec3(1, 0, 0); break;
			case GizmoHandle::plane_xz: m_gizmo_drag_plane_normal = orientation * glm::vec3(0, 1, 0); break;
			default: break;
		}
	}

	if (is_axis) {
		const auto [_, t2] = closestPointsBetweenLines(ray.origin, ray.direction, origin, m_gizmo_drag_axis);
		m_gizmo_drag_anchor = origin + m_gizmo_drag_axis * t2;
	} else {
		auto hit_t = rayPlaneIntersect(ray, origin, m_gizmo_drag_plane_normal);
		m_gizmo_drag_anchor = hit_t.has_value() ? ray.origin + ray.direction * (*hit_t) : origin;
	}
}

void Workspace::gizmoUpdateDrag() {
	auto primary = m_focused_node.as<Node3D>();
	if (m_gizmo_drag == GizmoHandle::none || not primary.exists() || m_extra_selected.empty()) {
		gizmoUpdateDragPrimary();
		return;
	}

	// multi-selection: drag the focused node as usual, measure what that
	// did this frame (translation, rotation, per-axis scale ratio) and
	// apply the same delta to every other selected node
	gizmoApplyToSelection(*primary, [&] { gizmoUpdateDragPrimary(); });
}

void Workspace::gizmoApplyToSelection(Node3D& primary, const std::function<void()>& edit) {
	primary.syncTransform();
	const glm::vec3 before_position = primary.world_position;
	const glm::quat before_rotation = primary.world_rotation;
	const glm::vec3 before_scale = primary.world_scale;

	edit();

	primary.syncTransform();
	const glm::vec3 moved = primary.world_position - before_position;
	const glm::quat turned = primary.world_rotation * glm::inverse(before_rotation);
	glm::vec3 ratio {1.0f};
	for (int axis = 0; axis < 3; ++axis) {
		if (std::abs(before_scale[axis]) > 0.0001f) {
			ratio[axis] = primary.world_scale[axis] / before_scale[axis];
		}
	}

	for (const auto& extra : m_extra_selected) {
		auto node = extra.as<Node3D>();
		if (not node.exists() || &*node == &primary) {
			continue;
		}
		node->syncTransform();
		node->world_position += moved;
		node->world_rotation = glm::normalize(turned * node->world_rotation);
		node->world_scale *= ratio;
		node->syncTransform();
		node->onEditorTransformChanged();
	}
}

auto Workspace::gizmoNudgeTool() const noexcept -> bool {
	return m_gizmo_tool == GizmoTool::translate || m_gizmo_tool == GizmoTool::rotate || m_gizmo_tool == GizmoTool::scale;
}

void Workspace::gizmoNudge(int dx, int dy) {
	auto node3d = m_focused_node.as<Node3D>();
	const std::optional<editor::CameraView> camera = viewportCamera();
	if (not node3d.exists() || not camera.has_value() || m_gizmo_drag != GizmoHandle::none || (dx == 0 && dy == 0)) {
		return;
	}
	if (not gizmoNudgeTool() || isPlaying()) {
		return;
	}

	const GizmoHandle handle = m_gizmo_last_handle;
	const bool is_axis = handle == GizmoHandle::axis_x || handle == GizmoHandle::axis_y || handle == GizmoHandle::axis_z;
	const bool is_centre = handle == GizmoHandle::center;
	// an axis or ring takes Left / Right only; Up / Down are ignored
	const int steps_x = dx;
	const int steps_y = (is_axis) ? 0 : dy;

	std::function<void()> edit;
	switch (m_gizmo_tool) {
		case GizmoTool::translate: {
			const float step = gizmo_nudge::stepSize(m_translate_snap.value, 0.1f);
			const glm::vec3 delta = gizmo_nudge::translation(
			    handle,
			    gizmoOrientation(),
			    glm::cross(editor::forward(*camera), editor::up(*camera)),
			    editor::up(*camera),
			    steps_x,
			    steps_y,
			    step
			);
			if (glm::dot(delta, delta) == 0.0f) {
				return;
			}
			// copies: the lambda runs after this case block ends
			edit = [&node3d, delta] {
				node3d->world_position += delta;
				node3d->syncTransform();
				node3d->onEditorTransformChanged();
			};
			break;
		}
		case GizmoTool::rotate: {
			const float angle =
			    glm::radians(gizmo_nudge::rotationDegrees(handle, steps_x, gizmo_nudge::stepSize(m_rotate_snap.value, 15.0f)));
			if (angle == 0.0f) {
				return;
			}
			// a ring turns about its axis, the center ring about the line to the camera
			const glm::vec3 axis = is_centre ? editor::forward(*camera) * -1.0f : axisDirectionFor(handle, gizmoOrientation());
			if (glm::dot(axis, axis) < 0.5f) {
				return;
			}
			edit = [&node3d, angle, axis] {
				node3d->world_rotation = glm::normalize(glm::angleAxis(angle, glm::normalize(axis)) * node3d->world_rotation);
				node3d->syncTransform();
				node3d->onEditorTransformChanged();
			};
			break;
		}
		default: {
			if (not is_axis && not is_centre) {
				return;
			}
			const float factor = gizmo_nudge::scaleFactor(steps_x, gizmo_nudge::stepSize(m_scale_snap.value, 0.1f));
			if (factor == 1.0f) {
				return;
			}
			edit = [&node3d, factor, is_centre, handle] {
				if (is_centre) {
					node3d->world_scale *= factor;
				} else {
					node3d->world_scale[static_cast<int>(handle) - static_cast<int>(GizmoHandle::axis_x)] *= factor;
				}
				node3d->syncTransform();
				node3d->onEditorTransformChanged();
			};
			break;
		}
	}

	// one key press is one undo step: the field's value before and after
	const FieldInfo* field = gizmoField(m_gizmo_tool, handle, *m_focused_node);
	if (field == nullptr || not m_history) {
		gizmoApplyToSelection(*node3d, edit);
		return;
	}
	node3d->syncTransform();
	std::string start = inspectorValue(*m_focused_node, *field);
	const bool owned = m_history->beginAtomic(
	    historyContext(event::HistoryOperation::change_value, m_focused_node, gizmo_nudge::k_history_subject, start, start)
	);
	gizmoApplyToSelection(*node3d, edit);
	m_history->beginAtomic(historyContext(
	    event::HistoryOperation::change_value,
	    m_focused_node,
	    gizmo_nudge::k_history_subject,
	    start,
	    inspectorValue(*m_focused_node, *field)
	));
	m_history->finishAtomic(owned);
}

void Workspace::gizmoUpdateDragPrimary() {
	if (m_gizmo_drag == GizmoHandle::none) {
		return;
	}

	auto node3d = m_focused_node.as<Node3D>();
	const std::optional<editor::CameraView> camera = viewportCamera();
	if (not node3d.exists() || !camera.has_value()) {
		gizmoEndDrag();
		return;
	}

	// Shift slows the cursor the drag follows; it may leave the viewport,
	// since the app keeps the pointer captured for the whole drag
	const glm::vec2 mouse =
	    m_gizmo_drag_cursor.update(m_gizmo_mouse_pos, m_shift_held, std::clamp(editorParams().gizmo_precision_factor, 0.01f, 1.0f));
	const glm::vec2 viewport_size = viewportSize();
	const Ray ray = editor::screenPointToRay(*camera, mouse, viewport_size);
	const glm::vec3 origin = m_gizmo_drag_start_world_pos;
	const bool is_axis =
	    m_gizmo_drag == GizmoHandle::axis_x || m_gizmo_drag == GizmoHandle::axis_y || m_gizmo_drag == GizmoHandle::axis_z;

	// every branch projects the current mouse ray onto the constraint
	// chosen in gizmoBeginDrag(), measures from the anchor, snaps the
	// delta and writes start-value + delta. writing absolute values keeps
	// the drag exact however many frames it spans.

	// size handles hand the measured delta (meters along the axis, or
	// degrees around the hinge, wrapped to +-180) to the node type's
	// INodeHandles::drag, which owns what "size" means for that type
	if (gizmo_layout::isSizeHandle(m_gizmo_drag)) {
		auto* handles = toast::gizmo::nodeHandlesFor(*m_focused_node);
		if (handles != nullptr && handles->kind(*m_focused_node, static_cast<i8>(m_gizmo_drag)) == toast::gizmo::DragKind::angle) {
			const float angle = hingeRayAngle(ray, origin, m_gizmo_drag_start_rotation, m_gizmo_drag_start_angle);
			gizmoApplySizeDrag(std::remainder(angle - m_gizmo_drag_start_angle, 360.0f));
		} else {
			const auto [_, t2] = closestPointsBetweenLines(ray.origin, ray.direction, origin, m_gizmo_drag_axis);
			const glm::vec3 current = origin + m_gizmo_drag_axis * t2;
			gizmoApplySizeDrag(glm::dot(current - m_gizmo_drag_anchor, m_gizmo_drag_axis));
		}

		if (auto* handles = toast::gizmo::nodeHandlesFor(*m_focused_node)) {
			if (const char* name = handles->field(*m_focused_node, static_cast<i8>(m_gizmo_drag)); name != nullptr) {
				m_focused_node->onReflectedFieldChanged(name);
			}
		}
		return;
	}

	// rotate: angle of the hit point around the ring, minus the start
	// angle, snapped in degrees, applied in world space on top of the start
	// rotation. a ray parallel to the ring plane just skips the frame
	if (m_gizmo_tool == GizmoTool::rotate) {
		auto hit_t = rayPlaneIntersect(ray, origin, m_gizmo_drag_plane_normal);
		if (not hit_t.has_value()) {
			return;
		}
		const auto [basis_u, basis_v] = gizmo_layout::ringBasis(m_gizmo_drag_axis);
		const glm::vec3 hit = ray.origin + ray.direction * (*hit_t) - origin;
		const float angle = std::atan2(glm::dot(hit, basis_v), glm::dot(hit, basis_u));

		// accumulate frame to frame rather than subtracting the start angle,
		// so crossing +-180 doesn't flip the drag and full turns keep counting
		m_gizmo_drag_swept_angle = gizmo_layout::accumulateAngle(m_gizmo_drag_swept_angle, m_gizmo_drag_previous_angle, angle);
		m_gizmo_drag_previous_angle = angle;
		const float delta_angle =
		    gizmo_drag::snapped(m_gizmo_drag_swept_angle, glm::radians(m_rotate_snap.value), gizmoSnapping(m_rotate_snap));

		m_gizmo_drag_current_angle = delta_angle;
		node3d->world_rotation = glm::normalize(glm::angleAxis(delta_angle, m_gizmo_drag_axis) * m_gizmo_drag_start_rotation);
		node3d->syncTransform();
		node3d->onEditorTransformChanged();
		return;
	}

	// scale: the center handle measures movement along camera up (drag up
	// to grow), an axis handle along its axis as drawn on screen. the factor
	// is snapped as a whole, so a 0.1 snap gives 1.0, 1.1, 1.2... and never
	// goes below 0.01
	if (m_gizmo_tool == GizmoTool::scale) {
		float factor = 1.0f;
		if (m_gizmo_drag == GizmoHandle::center) {
			auto hit_t = rayPlaneIntersect(ray, origin, m_gizmo_drag_plane_normal);
			if (not hit_t.has_value()) {
				return;
			}
			const glm::vec3 current = ray.origin + ray.direction * (*hit_t);
			const float delta_scalar = glm::dot(current - m_gizmo_drag_anchor, editor::up(*camera));
			// a world-space distance, made relative to the gizmo's own size so a
			// drag feels the same however far away the camera is
			factor = 1.0f + (delta_scalar / std::max(gizmoScale(), 0.0001f));
		} else if (is_axis) {
			// measured in pixels along the axis's on-screen direction, which
			// stays bounded when the axis points almost straight at the camera
			// (the world-space closest point runs off to infinity there)
			const std::optional<float> along = gizmo_drag::scaleAxisFactor(
			    gizmoProjection(*camera, viewport_size, origin),
			    origin,
			    m_gizmo_drag_axis,
			    gizmoScale(),
			    mouse - m_gizmo_drag_start_mouse
			);
			if (not along.has_value()) {
				return;
			}
			factor = *along;
		} else {
			return;
		}

		factor = std::max(gizmo_drag::snapped(factor, m_scale_snap.value, gizmoSnapping(m_scale_snap)), 0.01f);
		m_gizmo_drag_current_factor = factor;

		glm::vec3 new_scale = m_gizmo_drag_start_scale;
		if (m_gizmo_drag == GizmoHandle::center) {
			new_scale = m_gizmo_drag_start_scale * factor;
		} else {
			const auto axis_index = static_cast<int>(m_gizmo_drag) - static_cast<int>(GizmoHandle::axis_x);
			new_scale[axis_index] = m_gizmo_drag_start_scale[axis_index] * factor;
		}

		node3d->world_scale = new_scale;
		node3d->syncTransform();
		node3d->onEditorTransformChanged();
		return;
	}

	// translate
	// (also volume_faces). the delta is snapped per world component, not
	// along the drag axis, so a local-space drag on a rotated node can
	// still land off its own axis
	glm::vec3 delta {0.0f};
	if (is_axis) {
		const auto [_, t2] = closestPointsBetweenLines(ray.origin, ray.direction, origin, m_gizmo_drag_axis);
		const glm::vec3 current = origin + m_gizmo_drag_axis * t2;
		delta = glm::dot(current - m_gizmo_drag_anchor, m_gizmo_drag_axis) * m_gizmo_drag_axis;
	} else {
		auto hit_t = rayPlaneIntersect(ray, origin, m_gizmo_drag_plane_normal);
		if (not hit_t.has_value()) {
			return;
		}
		delta = (ray.origin + ray.direction * (*hit_t)) - m_gizmo_drag_anchor;
	}

	const bool snapping = gizmoSnapping(m_translate_snap);
	for (int axis = 0; axis < 3; ++axis) {
		delta[axis] = gizmo_drag::snapped(delta[axis], m_translate_snap.value, snapping);
	}

	node3d->world_position = m_gizmo_drag_start_world_pos + delta;
	node3d->syncTransform();
	node3d->onEditorTransformChanged();
}

void Workspace::gizmoEndDrag() {
	if (m_gizmo_drag == GizmoHandle::none) {
		return;
	}
	const GizmoHandle released = std::exchange(m_gizmo_drag, GizmoHandle::none);

	auto start = std::exchange(m_gizmo_history_start, std::nullopt);
	if (not start || not m_history) {
		return;
	}
	// drag transaction is still open so this only records the final value
	if (const auto* field = m_focused_node.exists() ? gizmoField(m_gizmo_tool, released, *m_focused_node) : nullptr) {
		m_history->beginAtomic(historyContext(
		    event::HistoryOperation::change_value,
		    m_focused_node,
		    std::format("{} changed", fieldLabel(*field)),
		    *start,
		    inspectorValue(*m_focused_node, *field)
		));
	}
	m_history->finishAtomic(true);
}

void Workspace::eventSubscriptions() {
	auto find_signal = [this](UID node_uid, std::string_view declaring_type, std::string_view signal_name) {
		auto node = findFrom(m_root_node, node_uid);
		const SignalInfo* signal = node.exists() && node->info() ? node->info()->getSignal(declaring_type, signal_name) : nullptr;
		return std::pair {node, signal};
	};

	auto send_signal_state = [this](UID node_uid) {
		event::SignalState state;
		state.node = node_uid;
		auto node = findFrom(m_root_node, node_uid);
		if (!node.exists() || !node->info()) {
			state.error = "The selected node no longer exists";
			event::send<event::SignalState>(state);
			return;
		}
		node->info()->forEachSignal([&](const NodeInfo& owner, const SignalInfo& signal) {
			auto& entry = state.signals.emplace_back();
			entry.declaring_type = owner.type;
			entry.signal = signal.name;
			if (!signal.get) {
				return;
			}
			for (const auto& connection : signal.get(&*node)) {
				auto target = findFrom(m_root_node, connection.target);
				auto& item = entry.connections.emplace_back();
				item.target = connection.target;
				item.target_name = target.exists() ? target->name() : "Missing node";
				item.target_type = target.exists() && target->info() ? std::string(target->info()->type) : std::string {};
				item.function = connection.function;
				item.source = connection.source;
				item.forwards_args = connection.forwards_args;
				item.bindings = connection.bindings;
			}
		});
		{
			for (const auto& signal : scripting::scriptSignals(*node)) {
				auto& entry = state.signals.emplace_back();
				entry.declaring_type = "Lua";
				entry.signal = signal;
				entry.arguments = scripting::scriptSignalArgTypes(*node, signal);
				for (const auto& connection : scripting::scriptSignalConnections(*node, signal)) {
					auto target = findFrom(m_root_node, connection.target);
					auto& item = entry.connections.emplace_back();
					item.target = connection.target;
					item.target_name = target.exists() ? target->name() : "Missing node";
					item.target_type = target.exists() && target->info() ? std::string(target->info()->type) : std::string {};
					item.function = connection.function;
					item.source = connection.source;
					item.forwards_args = connection.forwards_args;
					item.bindings = connection.bindings;
				}
			}
		}
		event::send<event::SignalState>(state);
	};

	m_listener.subscribe<event::RequestSignalState>([this, send_signal_state](const auto& e) {
		if (!isActiveWorkspace()) {
			return false;
		}
		send_signal_state(e.node);
		return true;
	});

	m_listener.subscribe<event::RequestSignalCallables>([this, find_signal](const auto& e) {
		if (!isActiveWorkspace()) {
			return false;
		}
		event::SignalCallables response;
		response.request = e.request;
		response.target_node = e.target_node;
		auto [source, signal] = find_signal(e.source_node, e.declaring_type, e.signal);
		auto target = findFrom(m_root_node, e.target_node);
		const bool is_lua_signal = e.declaring_type == "Lua";
		const bool lua_signal_exists =
		    source.exists() &&
		    std::ranges::any_of(scripting::scriptSignals(*source), [&](const std::string& name) { return name == e.signal; });
		if (!source.exists() || (!signal && !(is_lua_signal && lua_signal_exists)) || !target.exists() || !target->info()) {
			response.error = "The source signal or target node no longer exists";
			event::send<event::SignalCallables>(response);
			return true;
		}

		// list what the target can receive: reflected C++ methods, most
		// derived first so overrides hide base methods, then Lua functions,
		// merged by name. a callable is usable when it returns void and all
		// its parameters are bindable types; finally mark ones already
		// connected to this signal so the dialog grays them out
		std::unordered_map<std::string, size_t> by_name;
		for (auto* info = target->info(); info != nullptr; info = info->base_type) {
			for (const auto& method : info->methods) {
				if (by_name.contains(std::string(method.name))) {
					continue;
				}
				auto& callable = response.callables.emplace_back();
				callable.name = method.name;
				callable.declaring_class = std::string(info->type);
				callable.has_cpp = true;
				callable.compatible = method.return_type_id && *method.return_type_id == typeid(void);
				callable.forwards_args = !method.parameters.empty();
				for (const auto& parameter : method.parameters) {
					callable.parameters.push_back({std::string(parameter.name), std::string(parameter.type)});
					if (!signals::isBindableType(parameter.type) && callable.disabled_reason.empty()) {
						callable.compatible = false;
						callable.disabled_reason = std::format("Parameter '{}' is a container, which cannot be bound", parameter.name);
					}
				}
				by_name.emplace(callable.name, response.callables.size() - 1);
			}
		}

		{
			for (const auto& function : scripting::scriptFunctions(*target)) {
				auto found = by_name.find(function.name);
				if (found != by_name.end()) {
					response.callables[found->second].has_lua = true;
					continue;
				}
				auto& callable = response.callables.emplace_back();
				callable.name = function.name;
				callable.declaring_class = "Lua";
				callable.has_lua = true;
				callable.compatible = true;
				callable.forwards_args = !function.parameters.empty();
				for (size_t i = 0; i < function.parameters.size(); ++i) {
					const std::string type = i < function.parameter_types.size() ? function.parameter_types[i] : "any";
					callable.parameters.push_back({function.parameters[i], type});
					if (!signals::isBindableType(type) && callable.disabled_reason.empty()) {
						callable.compatible = false;
						callable.disabled_reason =
						    std::format("Parameter '{}' is a container, which cannot be bound", function.parameters[i]);
					}
				}
				by_name.emplace(callable.name, response.callables.size() - 1);
			}
		}

		std::vector<signals::ConnectionInfo> connections;
		if (is_lua_signal) {
			connections = scripting::scriptSignalConnections(*source, e.signal);
		} else if (signal->get) {
			connections = signal->get(&*source);
		}

		for (auto& callable : response.callables) {
			callable.already_connected = std::ranges::any_of(connections, [&](const auto& connection) {
				return connection.target == e.target_node && connection.function == callable.name;
			});
			if (callable.already_connected) {
				callable.disabled_reason = "Already connected";
			} else if (!callable.compatible && callable.disabled_reason.empty()) {
				callable.disabled_reason = "The function returns a value";
			}
		}
		event::send<event::SignalCallables>(response);
		return true;
	});

	m_listener.subscribe<event::AddSignalConnection>([this, find_signal, send_signal_state](const auto& e) {
		if (!isActiveWorkspace()) {
			return false;
		}
		auto [source, signal] = find_signal(e.source_node, e.declaring_type, e.signal);
		auto target = findFrom(m_root_node, e.target_node);
		auto&& src = source;
		auto&& sig = signal;
		auto context = historyContext(
		    event::HistoryOperation::change_value,
		    src,
		    std::format("Connected {}", e.signal),
		    {},
		    std::format("{}:{}", e.target_node, e.function)
		);
		recordHistory(std::move(context), [&] {
			bool connected = true;
			if (e.declaring_type == "Lua" && src.exists() && target.exists()) {
				connected = scripting::connectScriptSignal(*src, e.signal, *target, e.function, e.forwards_args, e.bindings);
				if (!connected) {
					TOAST_WARN("World", "Lua signal {} was not connected to {}:{}", e.signal, e.target_node, e.function);
				}
			} else if (src.exists() && sig && sig->connect && target.exists()) {
				connected = sig->connect(&*src, *target, e.function, signals::ConnectionSource::editor, e.forwards_args, e.bindings);
				if (!connected) {
					TOAST_WARN("World", "Signal {} was not connected to {}:{}", e.signal, e.target_node, e.function);
				}
			} else {
				TOAST_WARN(
				    "World",
				    "Couldn't connect signal {}::{} on {} to {}:{}",
				    e.declaring_type,
				    e.signal,
				    e.source_node,
				    e.target_node,
				    e.function
				);
			}
		});
		send_signal_state(e.source_node);
		return true;
	});

	m_listener.subscribe<event::RemoveSignalConnection>([this, find_signal, send_signal_state](const auto& e) {
		if (!isActiveWorkspace()) {
			return false;
		}
		auto [source, signal] = find_signal(e.source_node, e.declaring_type, e.signal);
		auto target = findFrom(m_root_node, e.target_node);
		auto&& src = source;
		auto&& sig = signal;
		auto context = historyContext(
		    event::HistoryOperation::change_value,
		    src,
		    std::format("Disconnected {}", e.signal),
		    std::format("{}:{}", e.target_node, e.function)
		);
		recordHistory(std::move(context), [&] {
			if (e.declaring_type == "Lua" && src.exists() && target.exists()) {
				scripting::disconnectScriptSignal(*src, e.signal, *target, e.function);
			} else if (src.exists() && sig && sig->disconnect && target.exists()) {
				sig->disconnect(&*src, *target, e.function, signals::ConnectionSource::editor);
			}
		});
		send_signal_state(e.source_node);
		return true;
	});

	m_listener.subscribe<event::ClearEditorSignalConnections>([this, find_signal, send_signal_state](const auto& e) {
		if (!isActiveWorkspace()) {
			return false;
		}
		auto [source, signal] = find_signal(e.source_node, e.declaring_type, e.signal);
		auto&& src = source;
		auto&& sig = signal;
		auto context = historyContext(event::HistoryOperation::change_value, src, std::format("Cleared {}", e.signal));
		recordHistory(std::move(context), [&] {
			if (e.declaring_type == "Lua" && src.exists()) {
				scripting::clearScriptSignal(*src, e.signal);
			} else if (src.exists() && sig && sig->clear) {
				sig->clear(&*src, signals::ConnectionSource::editor);
			}
		});
		send_signal_state(e.source_node);
		return true;
	});

	m_listener.subscribe<event::RequestWorkspaceHistory>([this](const auto& e) {
		if (e.workspace_handle != 0 && e.workspace_handle != m_handle.data()) {
			return false;
		}
		if (e.workspace_handle == 0 && m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		if (m_history) {
			m_history->sendInitial();
		}
		return true;
	});
	m_listener.subscribe<event::WorkspaceApplyHistorySnapshot>([this](const auto& e) {
		if (e.workspace_handle != m_handle.data() || !m_history) {
			return false;
		}
		m_history->apply(e);
		return true;
	});
	m_listener.subscribe<event::WorkspacePrepareHistoryMerge>([this](const auto& e) {
		if (e.workspace_handle != m_handle.data() || !m_history) {
			return false;
		}
		m_history->prepareMerge(e);
		return true;
	});

	m_listener.subscribe<event::WorkspaceResolveHistoryConflicts>([this](const auto& e) {
		if (e.workspace_handle != m_handle.data() || !m_history) {
			return false;
		}
		m_history->resolve(e);
		return true;
	});
	m_listener.subscribe<event::WorkspaceHistoryTransaction>([this](const auto& e) {
		if (e.workspace_handle != m_handle.data() || !m_history) {
			return false;
		}
		if (e.phase == event::WorkspaceHistoryTransaction::Phase::begin) {
			WorkspaceHistory::Context context;
			context.operation = e.operation;
			context.node = e.node;
			context.subject = e.subject;
			if (auto node = findFrom(m_root_node, e.node); node.exists()) {
				context.node_name = node->name();
			}
			m_history->begin(e.transaction, std::move(context));
		} else if (e.phase == event::WorkspaceHistoryTransaction::Phase::commit) {
			m_history->commit(e.transaction);
		} else {
			m_history->cancel(e.transaction);
		}
		return true;
	});

	m_listener.subscribe<event::RequestHierarchyUpdate>(
	    [this] {
		    if (m_handle.data() != Workspace::activeHandle().data()) {
			    return false;
		    }

		    event::send<event::UpdateHierarchyData>(m_root_node, m_handle.data());
		    return true;
	    },
	    100
	);

	m_listener.subscribe<event::WorkspaceCreateNode>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		TOAST_ASSERT(m_root_node.exists(), "World", "Trying to add a node to an invalid Workspace");

		auto parent = findFrom(m_root_node, e.parent);
		if (not parent.exists()) {
			TOAST_WARN("World", "Tried to create node on Workspace {} but parent couldn't be found", m_root_node->name());
			return true;
		}

		std::string created_name;
		recordHistory(historyContext(event::HistoryOperation::create, {}, "Created"), [&] {
			auto node = requestRuntimeCreate(parent, e.type);
			if (node.exists()) {
				created_name = node->name();
				if (node->hasCallable("createDefaultChildren")) {
					node->call("createDefaultChildren");
				}
			}
		});
		TOAST_INFO("World", "Created node {} in Workspace {}", created_name, m_root_node->name());
		event::send<event::RequestHierarchyUpdate>();
		return true;
	});

	m_listener.subscribe<event::WorkspaceRemoveNode>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		TOAST_ASSERT(m_root_node.exists(), "World", "Trying to add a node to an invalid Workspace");

		auto node = findFrom(m_root_node, e.target);
		if (not node.exists() || not node->parentInternal().exists()) {
			TOAST_WARN("World", "Tried to remove node on Workspace {} but the node couldn't be found", m_root_node->name());
			return true;
		}

		auto parent = node->parentInternal();
		auto name = std::string {node->name()};
		auto context = historyContext(event::HistoryOperation::remove, node, "Deleted");
		recordHistory(std::move(context), [&] {
			// nodes that register in begin must unregister in end or shutdown crashes
			node->propagateCallTick(node->info(), TickFunctionList::on_disable);
			node->propagateCallTick(node->info(), TickFunctionList::end);
			node->propagateCallTick(node->info(), TickFunctionList::destroy);

			std::erase(parent->m_children, node);
			destroyOwnedTree(node);
		});

		event::send<event::RequestHierarchyUpdate>();
		TOAST_INFO("World", "Removed node {} in Workspace {}", name, m_root_node->name());
		return true;
	});

	m_listener.subscribe<event::WorkspaceSave>([this](const auto& e) {
		if ((e.workspace_handle != 0 && e.workspace_handle != m_handle.data()) ||
		    (e.workspace_handle == 0 && m_handle.data() != Workspace::activeHandle().data())) {
			return false;
		}
		event::WorkspaceSaveCompleted completed;
		completed.workspace_handle = m_handle.data();
		completed.request = e.request;
		auto node = findFrom(m_root_node, e.target);
		if (not node.exists()) {
			TOAST_WARN("World", "Tried to save workspace but the target node couldn't be found");
			completed.error = "The workspace root could not be found";
			event::send<event::WorkspaceSaveCompleted>(completed);
			return true;
		}

		// save: a file's root takes the file's name (recorded as a rename so
		// undo reverts it), transforms are baked, and any open history step
		// is closed so the saved state is a clean revision. the prefab keeps
		// the root's original source uid when it has one, so a re-save
		// doesn't change the asset's identity. on success the app gets the
		// current snapshot to mark that revision as saved, and the asset
		// manifest reloads to pick up a new file
		const auto saved_name = std::filesystem::path(e.uri).stem().string();
		if (!saved_name.empty() && node->name() != saved_name) {
			auto context = historyContext(event::HistoryOperation::rename, node, "Renamed", std::string(node->name()), saved_name);
			recordHistory(std::move(context), [&] { node->m_name = saved_name; });
			event::send<event::RequestHierarchyUpdate>();
		}
		const editor::CaptureScope capture(*this);
		INodeOwner::updateTransforms(*m_root_node);
		if (m_history) {
			m_history->commit();
		}
		const UID saved_uid = assets::resolveURI(e.uri).value_or(node == m_root_node ? m_handle : UID(0));
		const UID origin = node == m_root_node ? node->m_source_prefab.uid() : UID(0);
		assets::Prefab prefab(*node, origin.data() != 0 ? origin : saved_uid);
		auto bytes = prefab.serialize(assets::SaveMode::editor);
		completed.success = assets::saveBytes(e.uri, bytes);
		if (completed.success) {
			TOAST_INFO("World", "Saved workspace {} to {}", node->name(), e.uri);
			completed.snapshot = assets::Prefab(*m_root_node, m_handle, assets::Prefab::Purpose::editor_snapshot).toBinary();
		} else {
			completed.error = "The workspace file could not be written";
		}
		event::send<event::WorkspaceSaveCompleted>(completed);

		event::send<event::ReloadAssetsManifest>();
		return true;
	});

	// matches on handle so background workspaces autosave too
	m_listener.subscribe<event::WorkspaceAutosave>([this](const auto& e) {
		if (e.handle != m_handle.data()) {
			return false;
		}
		if (not m_root_node.exists()) {
			return true;
		}

		const editor::CaptureScope capture(*this);
		assets::Prefab prefab(*m_root_node, m_handle);
		auto bytes = prefab.serialize(assets::SaveMode::editor);
		if (assets::saveBytes(e.uri, bytes)) {
			TOAST_INFO("World", "Autosaved workspace {} to {}", m_root_node->name(), e.uri);
		}
		return true;
	});

	m_listener.subscribe<event::WorkspaceMoveNodeTo>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		TOAST_ASSERT(m_root_node.exists(), "World", "Trying to add a node to an invalid Workspace");

		auto node = findFrom(m_root_node, e.target);
		if (not node.exists() || node == m_root_node) {
			TOAST_WARN("World", "Tried to move node on Workspace {} but the node couldn't be found", m_root_node->name());
			return true;
		}

		auto dest_parent = e.new_parent.data() == 0 ? node->parentInternal() : findFrom(m_root_node, e.new_parent);
		if (not dest_parent.exists()) {
			TOAST_WARN("World", "Couldn't find new parent on Workspace {}", m_root_node->name());
			return true;
		}

		if (findFrom(node, dest_parent->uid()).exists()) {
			TOAST_WARN("World", "Tried to move node {} into its own descendant", node->name());
			return true;
		}

		// the event says where with a new parent (0 = same parent) and a
		// predecessor sibling: 0 = first, UINT64_MAX = last, else after
		// that uid (last if it's gone). the history label names the old and
		// new parent for a reparent, or the old and new predecessor for a
		// reorder. moving into your own subtree was refused above.
		// a reparent keeps local transforms, so the node may jump in world
		// space; Node3D parents are refreshed down the moved subtree and
		// enabled state is re-inherited
		auto old_parent = node->parentInternal();
		const bool reparenting = old_parent != dest_parent;
		std::string previous;
		std::string current;
		if (reparenting) {
			previous = old_parent.exists() ? std::string {old_parent->name()} : "";
			current = dest_parent->name();
		} else {
			auto old_it = std::ranges::find(old_parent->m_children, node);
			if (old_it == old_parent->m_children.begin()) {
				previous = "Start";
			} else if (old_it != old_parent->m_children.end()) {
				previous = std::string {(*(old_it - 1))->name()};
			} else {
				previous = "End";
			}
			if (e.predecessor.data() == 0) {
				current = "Start";
			} else if (e.predecessor.data() == std::numeric_limits<uint64_t>::max()) {
				current = "End";
			} else if (auto predecessor = findFrom(m_root_node, e.predecessor); predecessor.exists()) {
				current = predecessor->name();
			}
		}
		auto context = historyContext(
		    reparenting ? event::HistoryOperation::reparent : event::HistoryOperation::move,
		    node,
		    reparenting ? "Change parent" : "Moved",
		    previous,
		    current
		);
		recordHistory(std::move(context), [&] {
			if (old_parent.exists()) {
				std::erase(old_parent->m_children, node);
			}

			node->m_parent = dest_parent;
			if (reparenting) {
				auto refresh = [](const Box<Node>& current, auto&& self) -> void {
					if (auto spatial = current.as<Node3D>(); spatial.exists()) {
						spatial->refreshTransformParent();
					}
					for (const auto& child : current->children()) {
						self(child, self);
					}
				};
				refresh(node, refresh);
				node->inheritedEnabled(dest_parent->enabled());
			}

			auto& children = dest_parent->m_children;
			uint64_t pred = e.predecessor.data();
			if (pred == 0) {
				children.insert(children.begin(), node);
			} else if (pred == std::numeric_limits<uint64_t>::max()) {
				children.push_back(node);
			} else {
				auto it = std::ranges::find_if(children, [pred](const Box<Node>& c) { return c->m_uid.data() == pred; });
				if (it != children.end()) {
					children.insert(it + 1, node);
				} else {
					children.push_back(node);
				}
			}
		});

		event::send<event::RequestHierarchyUpdate>();
		TOAST_INFO("World", "Moved node {} in Workspace {}", node->name(), m_root_node->name());
		return true;
	});

	m_listener.subscribe<event::SetFocusedNode>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		if (!m_root_node.exists()) {
			return false;
		}
		m_focused_node = findFrom(m_root_node, e.node);
		m_extra_selected.clear();
		for (const auto& uid : e.extra_nodes) {
			if (auto extra = findFrom(m_root_node, uid); extra.exists() && extra != m_focused_node) {
				m_extra_selected.push_back(extra);
			}
		}
		return false;
	});

	m_listener.subscribe<event::NodeChangeParam>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		toast::Box<Node> primary = e.node.data() != 0 ? findFrom(m_root_node, e.node) : m_focused_node;
		if (not primary.exists()) {
			return false;
		}
		const bool from_focus = primary == m_focused_node;

		// an Inspector edit: find the field by name, parse the text the way
		// the Inspector formats it (rotation as Euler degrees, references as
		// a uid looked up in this tree, everything else as prefab text), and
		// set it as one history step. editing the focused node also applies
		// to the rest of the selection, except transforms and the script
		// list, which stay per node. each node is its own step
		// secondary targets get the same value
		const auto apply = [&](toast::Box<Node> target, bool secondary) -> bool {
			const auto* field = target->info()->search(e.parameter);
			if (field == nullptr) {
				if (not secondary) {
					TOAST_WARN("World", "NodeChangeParam: unknown parameter '{}'", e.parameter);
				}
				return true;
			}
			if (secondary &&
			    (field->name == "position" || field->name == "rotation" || field->name == "scale" || field->name == "world_position" ||
			     field->name == "world_rotation" || field->name == "world_scale" || field->name == "m_scripts")) {
				return true;
			}

			std::any value;
			if (field->value_type == FieldType::quaternion_t && not field->is_array) {
				// the inspector edits rotation as euler degrees "x y z"; store it back as a quaternion
				glm::vec3 deg {0.0f, 0.0f, 0.0f};
				std::istringstream ss(e.value);
				ss >> deg.x >> deg.y >> deg.z;
				value = std::any {glm::quat(glm::radians(deg))};
			} else if (field->isNodeReference()) {
				auto parsed = assets::Prefab::valueFromString(field->value_type, false, e.value);
				if (not parsed.has_value()) {
					TOAST_WARN("World", "NodeChangeParam: couldn't parse '{}' for parameter '{}'", e.value, e.parameter);
					return true;
				}
				value = std::any {findFrom(*m_root_node, std::any_cast<UID>(*parsed))};
			} else {
				auto parsed = assets::Prefab::valueFromString(field->value_type, field->is_array, e.value);
				if (not parsed.has_value()) {
					TOAST_WARN("World", "NodeChangeParam: couldn't parse '{}' for parameter '{}'", e.value, e.parameter);
					return true;
				}
				value = std::move(*parsed);
			}

			const std::string previous = inspectorValue(*target, *field);
			auto context = historyContext(
			    event::HistoryOperation::change_value, target, std::format("{} changed", fieldLabel(*field)), previous, e.value
			);
			recordHistory(std::move(context), [&] {
				field->set(&*target, value);
				target->onReflectedFieldChanged(field->name);
				if (field->name == "m_scripts") {
					target->reloadScripts();
				}
			});

			if (field->name == "position" || field->name == "rotation" || field->name == "world_position" ||
			    field->name == "world_rotation") {
				if (auto node3d = target.template as<Node3D>(); node3d.exists()) {
					node3d->onEditorTransformChanged();
				}
			}

			if (field->name == "m_scripts") {
				event::send<event::RequestHierarchyUpdate>();
			}
			return true;
		};

		apply(primary, false);
		if (from_focus) {
			for (const auto& extra : m_extra_selected) {
				if (extra.exists() && extra != primary) {
					apply(extra, true);
				}
			}
		}
		return true;
	});

	m_listener.subscribe<event::NodeChangeLuaParam>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		auto target = e.node.data() != 0 ? findFrom(m_root_node, e.node) : m_focused_node;
		if (not target.exists()) {
			return false;
		}
		if (scripting::scriptInstanceCount(*target) == 0) {
			return true;
		}

		// the path is "<script index>:<variable path>", the index picking
		// which of the node's scripts. the value is parsed against the
		// script's declared variable schema
		const size_t colon = e.path.find(':');
		size_t instance = 0;
		if (colon == std::string::npos || std::from_chars(e.path.data(), e.path.data() + colon, instance).ec != std::errc {}) {
			TOAST_WARN("World", "NodeChangeLuaParam: malformed path '{}'", e.path);
			return true;
		}
		const auto var_path = std::string_view(e.path).substr(colon + 1);

		const scripting::ScriptSchema* schema = scripting::scriptInstanceSchema(*target, instance);
		const LuaVarDesc* desc = schema != nullptr ? schema->find(var_path) : nullptr;
		if (desc == nullptr) {
			TOAST_WARN("World", "NodeChangeLuaParam: unknown variable '{}'", e.path);
			return true;
		}

		auto find_node = [this](std::string_view uid_text) -> Box<Node> {
			if (uid_text.empty()) {
				return {};
			}
			UID uid(toast::UID::fromString(std::string(uid_text)));
			if (uid.data() == 0) {
				return {};
			}
			return findFrom(m_root_node, uid);
		};

		std::any value = parseLuaValue(*desc, e.value, find_node);
		if (value.has_value()) {
			std::string previous;
			if (auto old = scripting::getScriptVar(*target, instance, var_path); old.has_value()) {
				previous = stringifyLuaValue(*desc, old);
			}
			auto context =
			    // e.path is "<script index>:<var path>"; History shows the var's own label, "Speed changed" not "0:speed changed"
			    historyContext(
			        event::HistoryOperation::change_value,
			        target,
			        std::format("{} changed", desc->display_name.empty() ? desc->name : desc->display_name),
			        previous,
			        e.value
			    );
			recordHistory(std::move(context), [&] {
				if (scripting::setScriptVar(*target, instance, var_path, value)) {
					target->onScriptVarChanged(e.path);
				}
			});
		} else {
			TOAST_WARN("World", "NodeChangeLuaParam: couldn't parse '{}' for '{}'", e.value, e.path);
		}
		return true;
	});

	// renames go through their own event so the engine stays the source of truth
	m_listener.subscribe<event::NodeChangeName>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		if (not m_root_node.exists()) {
			return false;
		}
		auto node = findFrom(m_root_node, e.node);
		if (not node.exists()) {
			return false;
		}
		auto context = historyContext(event::HistoryOperation::rename, node, "Renamed", std::string {node->name()}, e.name);
		recordHistory(std::move(context), [&] { node->m_name = e.name; });
		event::send<event::RequestHierarchyUpdate>();
		return true;
	});

	m_listener.subscribe<event::NodeCallFunction>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		auto target = e.node.data() != 0 ? findFrom(m_root_node, e.node) : m_focused_node;
		if (!target.exists()) {
			return false;
		}

		const FunctionInfo* method = target->info()->getMethod(e.function);
		if (method == nullptr || not method->hasAttribute("Button") || method->return_type != "void" ||
		    not method->parameters.empty()) {
			TOAST_WARN("World", "NodeCallFunction: '{}' is not an inspector button", e.function);
			return true;
		}

		auto context = historyContext(event::HistoryOperation::call_function, target, std::format("{} invoked", e.function));
		recordHistory(std::move(context), [&] { target->info()->call(&*target, e.function); });
		return true;
	});

	m_listener.subscribe<event::NodeEnabled>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		if (not m_root_node.exists()) {
			return false;
		}
		auto node = findFrom(m_root_node, e.node);
		if (not node.exists()) {
			return false;
		}
		auto context = historyContext(
		    event::HistoryOperation::enable,
		    node,
		    "Enabled changed",
		    node->m_local_enabled ? "Enabled" : "Disabled",
		    e.enabled ? "Enabled" : "Disabled"
		);
		recordHistory(std::move(context), [&] { node->enabled(e.enabled); });
		return true;
	});

	m_listener.subscribe<event::WorkspaceSpawn>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		TOAST_ASSERT(m_root_node.exists(), "World", "Trying to spawn a node in an invalid Workspace");

		auto parent = findFrom(m_root_node, e.parent);
		if (not parent.exists()) {
			TOAST_WARN("World", "WorkspaceSpawn: parent {} not found", e.parent);
			return true;
		}

		auto context = historyContext(event::HistoryOperation::spawn_prefab, {}, "Spawn prefab", "", e.is_uri ? e.uri : e.uid.get());
		recordHistory(std::move(context), [&] {
			if (e.is_uri) {
				requestRuntimeSpawn(parent, e.uri);
			} else {
				requestRuntimeSpawn(parent, e.uid);
			}
		});
		// requestRuntimeSpawn only sends HierarchyChanged, which the Hierarchy panel doesn't listen to
		event::send<event::RequestHierarchyUpdate>();
		return true;
	});

	m_listener.subscribe<event::WorkspaceDuplicateNode>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}

		auto src = findFrom(m_root_node, e.source);
		auto par = findFrom(m_root_node, e.parent);
		if (not src.exists() || not par.exists()) {
			TOAST_WARN("World", "WorkspaceDuplicateNode: source or parent not found");
			return true;
		}
		auto history_context = historyContext(event::HistoryOperation::duplicate, {}, "Duplicated", std::string {src->name()}, "");
		recordHistory(std::move(history_context), [&] { duplicateNode(src, par, false); });

		event::send<event::RequestHierarchyUpdate>();
		TOAST_INFO("World", "Duplicated {} under {}", src->name(), par->name());
		return true;
	});

	m_listener.subscribe<event::NodeChangeType>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}

		auto target = findFrom(m_root_node, e.node);
		if (not target.exists()) {
			TOAST_WARN("World", "NodeChangeType: node not found");
			return true;
		}

		auto parent = target->parentInternal();
		if (not parent.exists()) {
			TOAST_WARN("World", "NodeChangeType: cannot change type of root node");
			return true;
		}
		auto history_context =
		    historyContext(event::HistoryOperation::retype, target, "Change type", std::string {target->info()->type}, e.type);
		recordHistory(std::move(history_context), [&] { retypeNode(target, e.type, false); });

		event::send<event::RequestHierarchyUpdate>();
		TOAST_INFO("World", "Changed node type to {}", e.type);
		return true;
	});

	// c# creates the empty file and meta before sending this
	// Asset creation is becoming an interconnected mess of c++ and c# and im starting to get mad -x
	m_listener.subscribe<event::WorkspacePromoteNode>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}

		auto target = findFrom(m_root_node, e.target);
		if (not target.exists()) {
			TOAST_WARN("World", "WorkspacePromoteNode: target not found");
			return true;
		}

		auto parent = target->parentInternal();
		if (not parent.exists()) {
			TOAST_WARN("World", "WorkspacePromoteNode: cannot promote root node");
			return true;
		}
		auto history_context = historyContext(event::HistoryOperation::promote, target, "Promote to prefab", "", e.path);
		recordHistory(std::move(history_context), [&] { promoteNode(target, e.path); });

		TOAST_INFO("World", "Promoted node to {}", e.path);
		return true;
	});

	// mirrored editor toolbar state; the active workspace is the one being edited
	m_listener.subscribe<event::SetGizmoTool>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		m_gizmo_tool = static_cast<GizmoTool>(e.tool);
		if (m_gizmo_tool != GizmoTool::ruler) {
			m_ruler.cancelPending();
		}
		m_ruler_hover_dirty = true;
		return true;
	});

	m_listener.subscribe<event::RulerCommand>([this](const auto& e) {
		if (e.workspace_handle != m_handle.data()) {
			return false;
		}
		if (e.kind == 0) {
			m_ruler.clear();
		} else {
			m_ruler.removeLast();
		}
		return true;
	});

	m_listener.subscribe<event::WindowKey>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		// Shift and Ctrl steer a gizmo drag (precision, snap flip). a
		// modifier key's own event goes by its action, since its mods may or
		// may not include itself yet; any other key's mods are the state
		{
			const bool down = e.action != event::window_input_released;
			bool shift = m_shift_held;
			bool ctrl = m_ctrl_held;
			if (e.key == k_sdl_left_shift || e.key == k_sdl_right_shift) {
				shift = down;
			} else if (e.key == k_sdl_left_ctrl || e.key == k_sdl_right_ctrl) {
				ctrl = down;
			} else {
				shift = (e.mods & k_sdl_mod_shift) != 0;
				ctrl = (e.mods & k_sdl_mod_ctrl) != 0;
			}
			gizmoSetModifiers(shift, ctrl);
		}
		if (auto* host = editor::WorkspaceHost::current()) {
			for (editor::IWorkspaceTool* tool : *host->tools()) {
				tool->key(access(), e.key, e.action);
			}
		}
		if (m_game_camera) {
			return false;
		}
		// arrow keys nudge the selection. the app only forwards keys while
		// the viewport has focus, and the fly camera has no use for arrows
		if (e.action != event::window_input_released && not isPlaying() && gizmoNudgeTool() &&
		    not m_editor_camera_controller.flying() && m_gizmo_drag == GizmoHandle::none && m_focused_node.exists() &&
		    (e.mods & (k_sdl_mod_ctrl | k_sdl_mod_alt)) == 0) {
			int dx = 0;
			int dy = 0;
			switch (e.key) {
				case k_sdl_key_left: dx = -1; break;
				case k_sdl_key_right: dx = 1; break;
				case k_sdl_key_up: dy = 1; break;
				case k_sdl_key_down: dy = -1; break;
				default: break;
			}
			if (dx != 0 || dy != 0) {
				gizmoNudge(dx, dy);
				return true;
			}
		}
		rulerKey(e.key, e.action);
		return false;
	});

	m_listener.subscribe<event::SetCoordinateSpace>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		m_world_space = e.world;
		return true;
	});

	m_listener.subscribe<event::SetSnapping>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		SnapSetting setting {e.enabled, e.value};
		switch (e.kind) {
			case 0: m_translate_snap = setting; break;
			case 1: m_rotate_snap = setting; break;
			case 2: m_scale_snap = setting; break;
			default: TOAST_WARN("World", "SetSnapping: unknown kind {}", e.kind); break;
		}
		return true;
	});

	m_listener.subscribe<event::SetCameraMode>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		m_game_camera = e.game;
		if (e.game) {
			// entering play, drop any in-progress gizmo interaction
			m_gizmo_hover = GizmoHandle::none;
			m_pick_press.reset();
			gizmoEndDrag();
		}
		applyActiveCamera();
		return true;
	});

	m_listener.subscribe<event::SetEditorCameraSettings>([this](const auto& e) {
		if (e.workspace_handle != 0 && e.workspace_handle != m_handle.data()) {
			return false;
		}
		if (e.workspace_handle == 0 && m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		m_editor_camera_controller.configure(e.mode, e.speed, e.horizontal_movement);
		// a zero in the message means an older sender that doesn't know the field: use the default
		const EditorParams& params = editorParams();
		m_editor_camera_controller.configureLens(
		    e.projection,
		    e.fov != 0.0f ? e.fov : params.camera_default_fov,
		    e.near_plane != 0.0f ? e.near_plane : params.camera_default_near,
		    e.far_plane != 0.0f ? e.far_plane : params.camera_default_far,
		    e.ortho_height != 0.0f ? e.ortho_height : params.camera_default_ortho_height
		);
		return true;
	});

	m_listener.subscribe<event::WindowMousePosition>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		if (m_game_camera) {
			return false;
		}
		m_gizmo_mouse_pos = {e.x, e.y};
		if (editor::IWorkspaceTool* tool = hoveringTool()) {
			tool->mouseMove(access());
		} else if (m_gizmo_drag != GizmoHandle::none) {
			gizmoUpdateDrag();
		} else {
			gizmoUpdateHover();
		}
		return false;
	});

	m_listener.subscribe<event::WindowMouseButton>(
	    [this](const auto& e) {
		    if (m_handle.data() != Workspace::activeHandle().data()) {
			    return false;
		    }
		    if (m_game_camera) {
			    return false;
		    }
		    // who gets the click, in order: the ruler tool; an extension tool,
		    // if it's mid-gesture or no gizmo handle is under the cursor; a
		    // extension gizmo (toast::gizmo) under the pointer; then the left
		    // button does gizmo drags and click-to-select. a press-release
		    // under 4 px is a click; anything longer was a camera drag
		    if (m_gizmo_tool == GizmoTool::ruler && rulerMouseButton(e.button, e.action, e.mods)) {
			    return false;
		    }
		    const bool pressed = e.action == event::window_input_pressed;
		    if ((toolBusy() || m_gizmo_hover == GizmoHandle::none) && m_gizmo_drag == GizmoHandle::none &&
				    (pressed || e.action == event::window_input_released) && toolMouseButton(e.button, pressed, e.mods)) {
			    return false;
		    }
		    if (e.button != 1) {
			    return false;
		    }
		    // the press carries the modifiers already held, for a drag that starts with Shift or Ctrl down
		    if (pressed) {
			    gizmoSetModifiers((e.mods & k_sdl_mod_shift) != 0, (e.mods & k_sdl_mod_ctrl) != 0);
		    }
		    m_mouse_down = pressed;
		    // an extension gizmo under the pointer takes the press and release
		    if (pressed && extensionGizmoCaptures()) {
			    m_extension_gizmo_press = true;
			    m_pick_press.reset();
			    return true;
		    }
		    if (!pressed && m_extension_gizmo_press) {
			    m_extension_gizmo_press = false;
			    return true;
		    }
		    const bool level = m_root_node.exists() && toolsPickNodes();
		    if (level && pressed) {
			    m_pick_press = m_gizmo_hover == GizmoHandle::none ? std::optional(m_gizmo_mouse_pos) : std::nullopt;
		    } else if (level && e.action == event::window_input_released && m_pick_press.has_value()) {
			    const bool click = glm::distance(*m_pick_press, m_gizmo_mouse_pos) < 4.0f && m_gizmo_drag == GizmoHandle::none;
			    m_pick_press.reset();
			    if (click) {
				    m_focused_node = pickNodeUnderMouse();
				    event::NodePicked picked;
				    picked.workspace_handle = m_handle.data();
				    picked.node = m_focused_node.exists() ? m_focused_node->uid() : UID {};
				    event::send<event::NodePicked>(picked);
			    }
		    }
		    if (e.action == event::window_input_pressed && m_gizmo_hover != GizmoHandle::none) {
			    gizmoBeginDrag(m_gizmo_hover);
			    return m_gizmo_drag != GizmoHandle::none;
		    }
		    if (e.action == event::window_input_released) {
			    const bool was_dragging = m_gizmo_drag != GizmoHandle::none;
			    gizmoEndDrag();
			    return was_dragging;
		    }
		    return false;
	    },
	    k_gizmo_input_priority
	);

	m_listener.subscribe<event::SetActiveWorkspace>([this](const auto& e) {
		if (e.handle == m_handle.data()) {
			applyActiveCamera();
		} else {
			// losing focus mid-drag
			gizmoEndDrag();
		}
		return false;
	});

	m_listener.subscribe<event::WorkspaceCopyNode>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		auto src = findFrom(m_root_node, e.source);
		if (not src.exists()) {
			TOAST_WARN("World", "WorkspaceCopyNode: source not found");
			return true;
		}
		const editor::CaptureScope capture(*this);
		s_clipboard = std::make_unique<assets::Prefab>(*src, UID(0), assets::Prefab::Purpose::instance_copy);
		return true;
	});

	m_listener.subscribe<event::WorkspacePasteNode>([this](const auto& e) {
		if (m_handle.data() != Workspace::activeHandle().data()) {
			return false;
		}
		if (not s_clipboard) {
			return true;
		}
		auto par = findFrom(m_root_node, e.parent);
		if (not par.exists()) {
			TOAST_WARN("World", "WorkspacePasteNode: parent not found");
			return true;
		}
		// same as duplicateNode() but from the shared clipboard, always at
		// the end of the parent. the clipboard is an instance_copy prefab,
		// so pasting into another workspace works
		auto history_context = historyContext(event::HistoryOperation::paste, {}, "Pasted");
		recordHistory(std::move(history_context), [&] {
			assets::Handle<assets::Prefab> handle(s_clipboard.get(), toast::UID(0), "");
			InstantiateContext ctx;
			ctx.resolver = [](toast::UID id) { return assets::load<assets::Prefab>(id); };
			seedPrefabContext(ctx, &*par);
			Box<Node> copy = instantiate(handle, ctx);
			if (not copy.exists()) {
				TOAST_WARN("World", "WorkspacePasteNode: instantiation failed");
				return;
			}

			auto regen = [&](auto& self, Box<Node>& node) -> void {
				INodeOwner::generateUid(node);
				for (auto& child : node->m_children) {
					self(self, child);
				}
			};
			regen(regen, copy);

			copy->m_name = uniqueChildName(*par, copy->name());
			copy->m_parent = par;
			par->m_children.emplace_back(copy);
			copy->m_state = par->m_state;
			copy->m_type = copy->isInstanceRoot() ? NodeType::root : NodeType::child;
			copy->m_inherited_enabled = par->enabled();

			copy->propagateCallTick(copy->info(), TickFunctionList::init);
			copy->propagateCallTick(copy->info(), TickFunctionList::begin);
			copy->enabled(true);
		});

		event::send<event::RequestHierarchyUpdate>();
		return true;
	});
}

auto Workspace::hoveringTool() -> editor::IWorkspaceTool* {
	auto* host = editor::WorkspaceHost::current();
	if (host == nullptr) {
		return nullptr;
	}
	for (editor::IWorkspaceTool* tool : *host->tools()) {
		if (tool->hovering(access())) {
			return tool;
		}
	}
	return nullptr;
}

auto Workspace::toolBusy() -> bool {
	auto* host = editor::WorkspaceHost::current();
	return host != nullptr &&
	       std::ranges::any_of(*host->tools(), [this](editor::IWorkspaceTool* tool) { return tool->busy(access()); });
}

auto Workspace::toolMouseButton(uint32_t button, bool pressed, int mods) -> bool {
	auto* host = editor::WorkspaceHost::current();
	if (host == nullptr) {
		return false;
	}
	for (editor::IWorkspaceTool* tool : *host->tools()) {
		if (tool->mouseButton(access(), button, pressed, mods)) {
			return true;
		}
	}
	return false;
}

auto Workspace::toolsPickNodes() -> bool {
	auto* host = editor::WorkspaceHost::current();
	return host == nullptr ||
	       std::ranges::all_of(*host->tools(), [this](editor::IWorkspaceTool* tool) { return tool->picksNodes(access()); });
}

void Workspace::nodeEnabledChanged(Node& node) noexcept {
	std::scoped_lock lock(m_enabled_changes_mutex);
	m_enabled_changes.push_back(node.box());
}

void Workspace::sendEnabledChanges() {
	std::vector<Box<Node>> changed;
	{
		std::scoped_lock lock(m_enabled_changes_mutex);
		changed.swap(m_enabled_changes);
	}
	// editor gets the whole tree only when this workspace becomes active
	if (changed.empty() || !isActiveWorkspace() || not m_root_node.exists()) {
		return;
	}

	// nodeEnabledChanged() can fire from any thread, so it only queues; we
	// drain here on the tick. each changed node sends itself and its whole
	// subtree (enabled is inherited) with the uid path from the root, which
	// is how the app finds rows in its tree without a full refresh.
	// duplicates in the queue are skipped by rid
	std::vector<event::HierarchyNodesEnabled::Entry> entries;
	std::unordered_set<std::uintptr_t> seen;
	const TreeReadLock lock(this);
	for (const Box<Node>& node : changed) {
		if (!node.exists() || !seen.insert(node->rid()).second) {
			continue;
		}
		std::vector<UID> path;
		for (const Node* n = &*node; n != nullptr; n = n->m_parent.exists() ? &*n->m_parent : nullptr) {
			path.push_back(n->uid());
		}
		std::ranges::reverse(path);

		const auto visit = [&](this auto&& self, const Node& current) -> void {
			entries.push_back({.path = path, .enabled = current.enabled()});
			for (const Box<Node>& child : current.children()) {
				if (child.exists()) {
					path.push_back(child->uid());
					self(*child);
					path.pop_back();
				}
			}
		};
		visit(*node);
	}
	event::send<event::HierarchyNodesEnabled>(std::move(entries), m_handle.data());
}

void Workspace::tick() {
	ZoneScoped;

	auto* viewport = toast::services::get<editor::IViewport>();
	auto* host = editor::WorkspaceHost::current();
	const bool drawn_as_other = viewport != nullptr && viewport->secondaryOwner() == static_cast<const INodeOwner*>(this);
	const bool walk_tree =
	    m_root_node.exists() && (isActiveWorkspace() || drawn_as_other || participatesIn(NodeOwnerParticipation::gameplay_tick));

	// the editor tick, in order:
	//   1. preview tickers and editor_tick, for trees that are visible but
	//      not running gameplay (editor_tick only for the active one, and
	//      not while a play workspace exists)
	//   2. editor camera, when active and not looking through the game camera
	//   3. extension tools
	//   4. transforms, so the renderer and gizmo see this frame's edits
	//   5. enabled-state deltas and the ruler
	//   6. the Inspector, throttled to 12 Hz, active workspace only
	// background tabs skip almost all of it, unless Show Others draws them
	if (!participatesIn(NodeOwnerParticipation::gameplay_tick)) {
		if (walk_tree) {
			if (host != nullptr) {
				host->tickPreviews(*m_root_node);
			}
			if (receivesEvents() && isActiveWorkspace()) {
				m_root_node->propagateCallTick(m_root_node->info(), TickFunctionList::editor_tick);
			}
		}
	}

	const bool camera_active = isActiveWorkspace() && !m_game_camera;
	m_editor_camera_controller.setEnabled(camera_active);
	if (camera_active) {
		m_editor_camera_controller.tick(static_cast<float>(Time::delta()), &m_editor_camera);
		// the override is a copy so every move goes out again
		if (viewport != nullptr) {
			viewport->setCameraOverride(&m_editor_camera);
		}
	}

	if (host != nullptr && isActiveWorkspace()) {
		for (editor::IWorkspaceTool* tool : *host->tools()) {
			tool->tick(access());
		}
	}

	if (walk_tree) {
		INodeOwner::updateTransforms(*m_root_node);
	}

	sendEnabledChanges();
	rulerTick();

	if (m_handle.data() != Workspace::activeHandle().data() || not m_focused_node.exists()) {
		m_inspector_accum = 0.0;
		return;
	}

	// inspector data is throttled to 12 fps
	m_inspector_accum += Time::delta();
	if (m_inspector_accum < 1.0 / 12.0) {
		return;
	}
	m_inspector_accum = 0.0;

	// the whole focused node goes out every time, not a diff: every
	// reflected field down the base chain as text, plus messages. a second
	// event carries one card per script with its variable schema, values
	// and defaults; the schema version lets the app skip rebuilding the
	// cards when only values changed
	std::vector<event::InspectorContent::InspectorField> fields;
	Node* node = &*m_focused_node;
	node->updateInspectorMessages();

	for (const NodeInfo* type = node->info(); type != nullptr; type = type->base_type) {
		for (const auto& field : type->all_fields) {
			std::any value = field.get(node);

			std::string text;
			if (field.value_type == FieldType::quaternion_t && not field.is_array) {
				// rotation is exchanged with the inspector as euler degrees, not as a raw quaternion
				glm::vec3 deg = glm::degrees(glm::eulerAngles(std::any_cast<glm::quat>(value)));
				text = std::format("{} {} {}", deg.x, deg.y, deg.z);
			} else if (field.value_type == FieldType::uid_t && not field.is_array) {
				if (auto* box = std::any_cast<Box<Node>>(&value); box != nullptr) {
					text = box->exists() ? (*box)->uid().get() : "";
				} else if (auto* id = std::any_cast<UID>(&value); id != nullptr) {
					text = id->data() != 0 ? id->get() : "";
				}
			} else {
				try {
					text = assets::Prefab::stringifyValue(field.value_type, field.is_array, value);
				} catch (const std::bad_any_cast&) { text = ""; }
			}
			// a play copy's root was instantiated from the play handle, which no asset has, so the Prefab field
			// read "(missing)"; show the scene it was copied from instead
			if (field.name == "m_source_prefab" && node == &*m_root_node && m_shown_origin.data() != 0) {
				text = m_shown_origin.get();
			}

			const nlohmann::json* attributes = field.attributeMap();
			if (attributes != nullptr && attributes->contains("Options")) {
				fields.emplace_back(field.name, text, node->inspectorOptions(field.name));
			} else {
				fields.emplace_back(field.name, text);
			}
		}
	}

	std::vector<NodeMessage> messages;
	for (const auto& m : m_focused_node->m_messages) {
		messages.push_back(m);
	}

	event::send<event::InspectorContent>(
	    m_focused_node->uid().get(), m_focused_node->name(), m_focused_node->enabled(), std::move(fields), std::move(messages)
	);

	std::vector<event::InspectorLuaContent::LuaScriptCard> cards;
	uint32_t lua_schema_version = 0;

	if (scripting::scriptInstanceCount(*node) > 0) {
		lua_schema_version = scripting::scriptSchemaVersion(*node);
		cards.reserve(scripting::scriptInstanceCount(*node));

		for (size_t i = 0; i < scripting::scriptInstanceCount(*node); ++i) {
			const scripting::ScriptSchema* schema = scripting::scriptInstanceSchema(*node, i);
			if (schema == nullptr) {
				continue;
			}

			auto make_field = [&](const LuaVarDesc& d) {
				event::InspectorLuaContent::LuaField f;
				f.path = std::format("{}:{}", i, d.path);
				f.name = d.name;
				f.kind = static_cast<uint32_t>(d.kind);
				f.is_array = d.is_array;
				f.ref_type = d.ref_type;
				f.ref_schema = d.ref_schema;
				f.value = stringifyLuaValue(d, scripting::getScriptVar(*node, i, d.path));
				f.default_value = stringifyLuaValue(d, d.default_value);
				f.display_name = d.display_name;
				f.read_only = d.read_only;
				f.hidden = d.hidden;
				f.min = d.min;
				f.max = d.max;
				f.unit = d.unit;
				f.enum_options = d.enum_options;
				return f;
			};

			event::InspectorLuaContent::LuaScriptCard card;
			card.script = i < node->scripts().size() ? std::string(node->scripts()[i].path()) : std::string {};
			for (const auto& d : schema->fields) {
				card.fields.push_back(make_field(d));
			}
			for (const auto& g : schema->groups) {
				event::InspectorLuaContent::LuaGroup group;
				group.name = g.name;
				for (const auto& d : g.fields) {
					group.fields.push_back(make_field(d));
				}
				for (const auto& sg : g.subgroups) {
					event::InspectorLuaContent::LuaSubgroup sub;
					sub.name = sg.name;
					for (const auto& d : sg.fields) {
						sub.fields.push_back(make_field(d));
					}
					group.subgroups.push_back(std::move(sub));
				}
				card.groups.push_back(std::move(group));
			}
			cards.push_back(std::move(card));
		}
	}

	event::send<event::InspectorLuaContent>(m_focused_node->uid().get(), lua_schema_version, std::move(cards));
}

void Workspace::collectOutlinedRids(std::vector<uint64_t>& rids) const {
	rids.clear();
	if (!m_focused_node.exists()) {
		return;
	}
	std::vector<Box<Node>> pending {m_focused_node};
	while (!pending.empty()) {
		const Box<Node> node = std::move(pending.back());
		pending.pop_back();
		if (!node.exists()) {
			continue;
		}
		rids.push_back(node->rid());
		for (Box<Node>& child : node->childrenSnapshot()) {
			pending.push_back(std::move(child));
		}
	}
}

auto Workspace::gizmoPointer() const -> toast::gizmo::Pointer {
	toast::gizmo::Pointer pointer;
	pointer.valid = !m_game_camera && !isPlaying();
	pointer.position = m_gizmo_mouse_pos;
	pointer.down = m_mouse_down;
	return pointer;
}

auto Workspace::ridOf(const UID& node) -> uint64_t {
	if (!m_root_node.exists()) {
		return 0;
	}
	const Box<Node> found = findFrom(m_root_node, node);
	return found.exists() ? found->rid() : 0;
}

auto Workspace::extensionGizmoCaptures() const -> bool {
	auto* gizmos = toast::services::get<toast::gizmo::IGizmos>();
	return gizmos != nullptr && gizmos->capturing();
}

auto Workspace::gizmoRenderState() const -> GizmoRenderState {
	GizmoRenderState state;
	if (m_game_camera) {
		return state;
	}
	const bool has_node = m_focused_node.as<Node3D>().exists();
	const bool interactive = has_node;

	if (interactive) {
		const auto [dots, count] = collectSizeHandles();
		state.size_handle_count = count;
		state.size_handle_scale = gizmoScale();
		for (uint32_t i = 0; i < count; ++i) {
			state.size_handles[i] = {.world_position = dots[i].world_position, .handle = dots[i].handle};
		}
	}

	const bool tool_has_gizmo = m_gizmo_tool == GizmoTool::translate || m_gizmo_tool == GizmoTool::rotate ||
	                            m_gizmo_tool == GizmoTool::scale || m_gizmo_tool == GizmoTool::volume_faces;
	state.visible = interactive && tool_has_gizmo;
	if (not state.visible) {
		state.hover = m_gizmo_hover;
		state.active = m_gizmo_drag;
		return state;
	}
	state.tool = m_gizmo_tool == GizmoTool::volume_faces ? GizmoTool::translate : m_gizmo_tool;
	state.origin = gizmoOrigin();
	if (const std::optional<editor::CameraView> camera = viewportCamera()) {
		const GizmoProjection projection = gizmoProjection(*camera, viewportSize(), state.origin);
		state.view_dir = projection.view_dir;
		state.camera_right = projection.right;
		state.camera_up = projection.up;
		state.world_per_px = projection.world_per_px;
	}
	state.orientation = gizmoOrientation();
	state.hover = m_gizmo_hover;
	state.active = m_gizmo_drag;
	state.drag_scale_factor = m_gizmo_drag_current_factor;

	// drag feedback: where the move began (the gizmo can sit at a pivot
	// rather than the node origin, so offset the origin by the node's move),
	// the rotate ring and angle for the wedge, and whether the tool snaps
	// right now (the toggle, flipped while Ctrl is held mid-drag)
	if (m_gizmo_drag != GizmoHandle::none && !gizmo_layout::isSizeHandle(m_gizmo_drag)) {
		if (auto node3d = m_focused_node.as<Node3D>(); node3d.exists()) {
			state.drag_start_origin = state.origin - (node3d->world_position - m_gizmo_drag_start_world_pos);
		}
		state.drag_axis = m_gizmo_drag_axis;
		state.drag_start_angle = m_gizmo_drag_start_angle;
		state.drag_angle = m_gizmo_drag_current_angle;
	}
	switch (state.tool) {
		case GizmoTool::translate: state.snapping = gizmoSnapping(m_translate_snap); break;
		case GizmoTool::rotate: state.snapping = gizmoSnapping(m_rotate_snap); break;
		case GizmoTool::scale: state.snapping = gizmoSnapping(m_scale_snap); break;
		default: break;
	}
	state.line_width_px = std::clamp(editorParams().gizmo_line_width_px, 0.5f, 16.0f);
	state.show_labels = editorParams().gizmo_show_labels;
	return state;
}

}

namespace toast {

auto Workspace::mouseRay(const glm::vec2& mouse) const -> std::optional<Ray> {
	const std::optional<editor::CameraView> camera = viewportCamera();
	const glm::vec2 size = viewportSize();
	if (!camera.has_value() || size.x <= 0.0F || size.y <= 0.0F) {
		return std::nullopt;
	}
	return editor::screenPointToRay(*camera, mouse, size);
}

auto Workspace::pickSceneHit() -> std::optional<SceneHit> {
	const std::optional<Ray> ray = mouseRay(m_gizmo_mouse_pos);
	if (!ray.has_value() || !m_root_node.exists()) {
		return std::nullopt;
	}
	const glm::vec3 direction = glm::normalize(ray->direction);
	auto hit = picking::pick(m_root_node, ray->origin, direction);
	if (!hit.has_value()) {
		return std::nullopt;
	}
	return SceneHit {.node = std::move(hit->node), .t = hit->t, .position = ray->origin + direction * hit->t};
}

auto Workspace::pickNodeUnderMouse() -> Box<Node> {
	const std::optional<SceneHit> hit = pickSceneHit();
	if (!hit.has_value()) {
		return {};
	}
	Box<Node> best = hit->node;
	while (best.exists() && best->m_prefab_interior) {
		best = best->parent();
	}
	return best;
}

auto Workspace::findPrefabInstance(UID prefab, UID instance) -> Box<Node> {
	if (!m_root_node.exists()) {
		return {};
	}
	if (instance.data() != 0) {
		if (Box<Node> found = findFrom(*m_root_node, instance); found.exists()) {
			return found;
		}
	}
	const auto search = [&](this auto&& self, const Box<Node>& node) -> Box<Node> {
		if (node->isInstanceRoot() && node->sourcePrefab().uid() == prefab) {
			return node;
		}
		for (const Box<Node>& child : node->children()) {
			if (Box<Node> found = self(child); found.exists()) {
				return found;
			}
		}
		return {};
	};
	return search(m_root_node);
}

}
