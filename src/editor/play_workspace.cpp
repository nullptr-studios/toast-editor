/**
 * @file play_workspace.cpp
 *
 * @ingroup api_editor_native
 */

#include "play_workspace.hpp"

#include "workspace_events.hpp"
#include "workspace_host_impl.hpp"

#include <toast/assets/assets.hpp>
#include <toast/assets/prefab.hpp>
#include <toast/settings/console/console.hpp>
#include <toast/thread_pool.hpp>
#include <toast/world/node.hpp>
#include <toast/world/owners.hpp>
#include <toast/world/world_events.hpp>

namespace toast {

namespace _detail {
/// Editing workspaces answer receivesEvents() from the play count, so their node listeners have to be
/// switched whenever it changes; otherwise their script copies keep handling the game's events
/// @param self The workspace that triggered the change; it handles its own listeners
static void syncOtherListeners(const INodeOwner* self) {
	toast::owners::forEach([self](UID, INodeOwner& owner) {
		if (&owner != self) {
			owner.syncListenerState();
		}
	});
}
}

using namespace _detail;

PlayWorkspace::PlayWorkspace(UID handle, assets::Prefab& prefab, PlayMode mode) : Workspace(handle, EmptyTag {}), m_mode(mode) {
	ZoneScoped;

	// count first: from here on editing workspaces stop taking events.
	// the prefab is copied and owned so the handle below stays valid for
	// the workspace's whole life, and its uid is the workspace handle
	s_instances.fetch_add(1, std::memory_order_release);
	syncOtherListeners(this);
	m_owned_source_prefab = std::make_unique<assets::Prefab>(prefab);
	assets::Handle<assets::Prefab> file(m_owned_source_prefab.get(), handle, "");

	INodeOwner::InstantiateContext ctx;
	ctx.resolver = [](toast::UID id) { return assets::load<assets::Prefab>(id); };
	Box<Node> node = instantiate(file, ctx);
	if (not node.exists()) {
		TOAST_ERROR("World", "Failed to instantiate play workspace {}", m_handle);
		return;
	}
	// node->propagateCallTick(node->info(), TickFunctionList::load);

	// turn the instance into a world root, run init, then enable it. begin
	// and on_enable wait for the first active tick so nothing starts in a
	// background tab
	node->m_parent = {};
	node->changeNodeState(NodeState::root);
	node->m_type = NodeType::world_root;
	node->m_inherited_enabled = true;

	m_scheduler.runLifecycle(*node, TickFunctionList::init);
	node->m_local_enabled = true;

	m_root_node = node;
	initializeHistory(false, false);

	m_listener.subscribe<event::WorkspacePause>([this](const auto& e) {
		if (e.handle != m_handle.data()) {
			return false;
		}
		m_paused = e.paused;
		TOAST_INFO("World", "Play workspace {} {}", m_root_node->name(), m_paused ? "paused" : "resumed");
		return true;
	});

	// a hierarchy change can add or remove nodes, so rebuild the schedule.
	// returns false so the workspace's own handler still sees it
	m_listener.subscribe<event::RequestHierarchyUpdate>([this] {
		m_schedule_dirty = true;
		return false;
	});

	// the console's node, show and hide commands look nodes up from World::root(), which stays empty
	// in the editor: the game lives in this workspace, so point them here. The destructor takes it
	// back: this lambda's code lives in our DLL, and a console still holding it after the project
	// closes (and the DLL unloads) crashes the next project's Engine::init when it replaces it
	console::Console::get().setNodeRoot([root = m_root_node]() -> Box<Node> { return root; });

	TOAST_INFO("World", "Created play workspace from {}", m_root_node->name());
}

PlayWorkspace::~PlayWorkspace() {
	// game jobs must finish before the scheduler and tree die
	ThreadPool::waitLowPriorityIdle();
	// the last play workspace going hands the console back an empty root, which answers "no world
	// root" just like World::root() does in the editor (World isn't exported, so we can't restore it)
	if (s_instances.fetch_sub(1, std::memory_order_acq_rel) == 1) {
		console::Console::get().setNodeRoot({});
	}
	syncOtherListeners(this);
	event::send<event::SceneChanged>();
	if (not m_root_node.exists()) {
		return;
	}

	TOAST_INFO("World", "Destroying play workspace {}", m_root_node->name());
}

auto PlayWorkspace::name() -> std::string {
	return Workspace::name();
}

void PlayWorkspace::registerDependency(Node& from, Node& to) {
	if (m_scheduler.registerDependency(from, to)) {
		m_schedule_dirty = true;
	}
}

void PlayWorkspace::unregisterDependency(Node& from, Node& to) {
	if (m_scheduler.unregisterDependency(from, to)) {
		m_schedule_dirty = true;
	}
}

void PlayWorkspace::registerInteraction(Node& first, Node& second) {
	m_scheduler.registerInteraction(first, second);
}

void PlayWorkspace::tick() {
	ZoneScoped;

	if (participatesIn(NodeOwnerParticipation::gameplay_tick) && m_root_node.exists()) {
		if (!m_started) {
			m_scheduler.runLifecycle(*m_root_node, TickFunctionList::begin);
			m_scheduler.runLifecycle(*m_root_node, TickFunctionList::on_enable);
			m_started = true;
		}

		// play hooks run after early_tick so they see this frame's input and
		// spawns, and before the transform update so whatever they move is
		// in place for tick and for rendering
		if (!m_paused) {
			if (m_schedule_dirty) {
				computeSchedule();
				m_schedule_dirty = false;
			}

			m_scheduler.runPhase(m_scheduler.schedule.early_tick, TickFunctionList::early_tick, "early_tick");
			if (const auto* host = editor::WorkspaceHost::current()) {
				host->runPlayHooks();
			}

			INodeOwner::updateTransforms(*m_root_node);

			m_scheduler.runPhase(m_scheduler.schedule.tick, TickFunctionList::tick, "tick");
		}
	}

	// the editor side (camera, gizmo, inspector) runs even while paused so
	// you can inspect a frozen frame
	if (isActiveWorkspace()) {
		Workspace::tick();
	}
}

void PlayWorkspace::fixedTick() {
	if (m_started && !m_paused && isActiveWorkspace()) {
		m_scheduler.runFixedTick();
	}
}

void PlayWorkspace::lateTick() {
	if (m_started && !m_paused && isActiveWorkspace()) {
		m_scheduler.runPhase(m_scheduler.schedule.late_fixed_tick, TickFunctionList::late_fixed_tick, "late_fixed_tick");
		m_scheduler.runPhase(m_scheduler.schedule.late_tick, TickFunctionList::late_tick, "late_tick");
	}
}

auto PlayWorkspace::participatesIn(NodeOwnerParticipation /*use*/) const noexcept -> bool {
	return isActiveWorkspace();
}

void PlayWorkspace::computeSchedule() {
	ZoneScoped;

	std::vector<Box<Node>> all_nodes;
	{
		std::scoped_lock lock(nodes_mutex);
		forEachNode([&](const _detail::ControlBox& node) {
			if (!node.node || node.node->m_state == NodeState::destroy) {
				return;
			}
			all_nodes.emplace_back(node.node->box());
		});
	}

	m_scheduler.compute(all_nodes);
}

}
