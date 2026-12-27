/**
 * @file workspace_host.cpp
 * @author Xein
 * @date 15 Dec 2026
 *
 *
 * @ingroup api_editor_native
 */

#include "workspace.hpp"
#include "workspace_events.hpp"
#include "workspace_host_impl.hpp"

#include <algorithm>
#include <chrono>
#include <ranges>
#include <toast/world/node_3d.hpp>

namespace toast {

/**
 * @brief editor::IWorkspace on top of a toast::Workspace: thin forwards to its protected members
 *
 * It's a friend of Workspace, which is why extensions get at retype, promote
 * and history without Workspace exposing them publicly. One is created
 * lazily per workspace by Workspace::access() and lives as long as it.
 *
 * @ingroup api_editor_native
 */
class WorkspaceAccess final : public editor::IWorkspace {
public:
	/**
	 * @brief Wraps a workspace
	 * @param workspace  The workspace; must outlive this object
	 */
	explicit WorkspaceAccess(Workspace& workspace) : m_workspace(workspace) { }

	[[nodiscard]]
	auto handle() const -> u64 override {
		return m_workspace.m_handle.data();
	}

	[[nodiscard]]
	auto owner() -> INodeOwner& override {
		return m_workspace;
	}

	[[nodiscard]]
	auto root() const -> Box<Node> override {
		return m_workspace.m_root_node;
	}

	[[nodiscard]]
	auto focused() const -> Box<Node> override {
		return m_workspace.m_focused_node;
	}

	/// @copydoc editor::IWorkspace::select
	void select(const Box<Node>& node) override {
		m_workspace.m_focused_node = node;
		event::NodePicked picked;
		picked.workspace_handle = handle();
		picked.node = node.exists() ? node->uid() : UID {};
		event::send<event::NodePicked>(picked);
	}

	[[nodiscard]]
	/// @copydoc editor::IWorkspace::find
	auto find(const UID& uid) -> Box<Node> override {
		if (!m_workspace.m_root_node.exists()) {
			return {};
		}
		return m_workspace.findFrom(*m_workspace.m_root_node, uid);
	}

	[[nodiscard]]
	auto mouse() const -> glm::vec2 override {
		return m_workspace.m_gizmo_mouse_pos;
	}

	[[nodiscard]]
	auto mouseRay(glm::vec2 mouse) const -> std::optional<editor::Ray> override {
		return m_workspace.mouseRay(mouse);
	}

	[[nodiscard]]
	auto translateSnap() const -> float override {
		return m_workspace.m_translate_snap.enabled ? m_workspace.m_translate_snap.value : 0.0f;
	}

	void record(editor::HistoryEntry entry, const std::function<void()>& mutation) override {
		WorkspaceHistory::Context context;
		context.operation = static_cast<event::HistoryOperation>(entry.operation);
		context.node = entry.node;
		context.node_name = std::move(entry.node_name);
		context.subject = std::move(entry.subject);
		context.previous_value = std::move(entry.previous_value);
		context.current_value = std::move(entry.current_value);
		m_workspace.recordHistory(std::move(context), mutation);
	}

	/// @copydoc editor::IWorkspace::createNode
	auto createNode(const Box<Node>& parent, std::string_view type) -> Box<Node> override {
		return parent.exists() ? m_workspace.requestRuntimeCreate(const_cast<Node&>(*parent), type) : Box<Node> {};
	}

	auto allocateNode(std::string_view type) -> Box<Node> override { return m_workspace.nodeAllocation(type); }

	/// @copydoc editor::IWorkspace::duplicateNode
	auto duplicateNode(const Box<Node>& source, const Box<Node>& parent, bool after_source) -> Box<Node> override {
		return m_workspace.duplicateNode(source, parent, after_source);
	}

	/// @copydoc editor::IWorkspace::retypeNode
	auto retypeNode(Box<Node>& target, std::string_view type, bool keep_fields) -> Box<Node> override {
		return m_workspace.retypeNode(target, type, keep_fields);
	}

	/// @copydoc editor::IWorkspace::promoteNode
	auto promoteNode(Box<Node>& target, std::string_view path) -> Box<Node> override {
		return m_workspace.promoteNode(target, path);
	}

	/// @copydoc editor::IWorkspace::reparent
	void reparent(const Box<Node>& node, const Box<Node>& parent, usize index) override {
		m_workspace.reparentNode(node, parent, index);
	}

	/// @copydoc editor::IWorkspace::detach
	void detach(const Box<Node>& node) override { m_workspace.detachNode(node); }

	/// @copydoc editor::IWorkspace::destroyTree
	void destroyTree(Box<Node>& root) override { m_workspace.destroyOwnedTree(root); }

	[[nodiscard]]
	/// @copydoc editor::IWorkspace::uniqueChildName
	auto uniqueChildName(const Node& parent, std::string_view base) const -> std::string override {
		return Workspace::uniqueChildName(parent, base);
	}

	void refreshHierarchy() override { event::send<event::RequestHierarchyUpdate>(); }

private:
	Workspace& m_workspace;    ///< The wrapped workspace
};

auto Workspace::access() -> editor::IWorkspace& {
	if (!m_access) {
		m_access = std::make_shared<WorkspaceAccess>(*this);
	}
	return *m_access;
}

void Workspace::detachNode(Box<Node> node) {
	if (!node.exists()) {
		return;
	}
	if (Box<Node> old = node->parentInternal(); old.exists()) {
		std::erase(old->m_children, node);
	}
	node->m_parent = {};
}

void Workspace::reparentNode(Box<Node> node, Box<Node> parent, usize index) {
	if (!node.exists() || !parent.exists()) {
		return;
	}
	if (Box<Node> old = node->parentInternal(); old.exists()) {
		std::erase(old->m_children, node);
	}
	node->m_parent = parent;
	// the index is clamped so an index past the end appends, then every
	// Node3D in the moved subtree re-reads its parent so world transforms
	// follow the new parent on the next update
	auto& children = parent->m_children;
	children.insert(children.begin() + static_cast<std::ptrdiff_t>(std::min(index, children.size())), node);

	const auto refresh = [](this auto&& self, Box<Node> current) -> void {
		if (auto spatial = current.as<Node3D>(); spatial.exists()) {
			spatial->refreshTransformParent();
		}
		for (const Box<Node>& child : current->children()) {
			self(child);
		}
	};
	refresh(node);
}

}

namespace editor {

namespace _detail {

/// What WorkspaceHost::current() returns; set by the extension on init and cleared on unload
static std::atomic<WorkspaceHost*> g_host {nullptr};

}

using namespace _detail;

WorkspaceHost::WorkspaceHost(Finder find) : m_find(std::move(find)) {
	const auto now = static_cast<u64>(std::chrono::steady_clock::now().time_since_epoch().count());
	m_instance = now ^ reinterpret_cast<std::uintptr_t>(this);
}

auto WorkspaceHost::current() noexcept -> WorkspaceHost* {
	return g_host.load(std::memory_order_acquire);
}

void WorkspaceHost::install(WorkspaceHost* host) noexcept {
	g_host.store(host, std::memory_order_release);
}

auto WorkspaceHost::active() -> IWorkspace* {
	return find(toast::Workspace::activeHandle().data());
}

auto WorkspaceHost::find(u64 handle) -> IWorkspace* {
	toast::Workspace* workspace = handle != 0 && m_find ? m_find(handle) : nullptr;
	return workspace != nullptr ? &workspace->access() : nullptr;
}

void WorkspaceHost::registerTool(IWorkspaceTool* tool) {
	if (tool == nullptr) {
		return;
	}
	std::scoped_lock lock(m_mutex);
	auto next = std::make_shared<std::vector<IWorkspaceTool*>>(*m_tools);
	if (std::ranges::find(*next, tool) == next->end()) {
		next->push_back(tool);
	}
	m_tools = std::move(next);
}

void WorkspaceHost::unregisterTool(IWorkspaceTool* tool) {
	std::scoped_lock lock(m_mutex);
	auto next = std::make_shared<std::vector<IWorkspaceTool*>>(*m_tools);
	std::erase(*next, tool);
	m_tools = std::move(next);
}

auto WorkspaceHost::registerPreviewTicker(PreviewTicker ticker) -> u64 {
	std::scoped_lock lock(m_mutex);
	const u64 id = m_next_id++;
	auto next = std::make_shared<std::vector<Entry<PreviewTicker>>>(*m_tickers);
	next->push_back({id, std::move(ticker)});
	m_tickers = std::move(next);
	return id;
}

auto WorkspaceHost::registerPlayHook(PlayHook hook) -> u64 {
	std::scoped_lock lock(m_mutex);
	const u64 id = m_next_id++;
	auto next = std::make_shared<std::vector<Entry<PlayHook>>>(*m_play_hooks);
	next->push_back({id, std::move(hook)});
	m_play_hooks = std::move(next);
	return id;
}

void WorkspaceHost::unregister(u64 id) {
	std::scoped_lock lock(m_mutex);
	auto tickers = std::make_shared<std::vector<Entry<PreviewTicker>>>(*m_tickers);
	std::erase_if(*tickers, [id](const auto& entry) { return entry.id == id; });
	m_tickers = std::move(tickers);
	auto hooks = std::make_shared<std::vector<Entry<PlayHook>>>(*m_play_hooks);
	std::erase_if(*hooks, [id](const auto& entry) { return entry.id == id; });
	m_play_hooks = std::move(hooks);
}

void WorkspaceHost::unregisterCaptureHook(u64 id) {
	std::scoped_lock lock(m_mutex);
	auto captures = std::make_shared<std::vector<Entry<CaptureHook>>>(*m_capture_hooks);
	std::erase_if(*captures, [id](const auto& entry) { return entry.id == id; });
	m_capture_hooks = std::move(captures);
}

auto WorkspaceHost::registerCaptureHook(CaptureHook hook) -> u64 {
	std::scoped_lock lock(m_mutex);
	const u64 id = m_next_id++;
	auto next = std::make_shared<std::vector<Entry<CaptureHook>>>(*m_capture_hooks);
	next->push_back({id, std::move(hook)});
	m_capture_hooks = std::move(next);
	return id;
}

void WorkspaceHost::setRulerSnapStep(float step) {
	m_ruler_snap_step.store(step > 0.0f ? step : 0.1f, std::memory_order_relaxed);
}

auto WorkspaceHost::tools() const -> std::shared_ptr<const std::vector<IWorkspaceTool*>> {
	std::scoped_lock lock(m_mutex);
	return m_tools;
}

void WorkspaceHost::tickPreviews(const toast::Node& root) const {
	std::shared_ptr<const std::vector<Entry<PreviewTicker>>> tickers;
	{
		std::scoped_lock lock(m_mutex);
		tickers = m_tickers;
	}
	if (tickers->empty()) {
		return;
	}
	// depth first over the whole tree; the first ticker that claims a node
	// wins, so two extensions that both know a type don't tick it twice. the
	// children are visited either way, a ticker can't prune a subtree
	const auto visit = [&](this auto&& self, const toast::Node& node) -> void {
		for (const auto& entry : *tickers) {
			if (entry.fn(const_cast<toast::Node&>(node))) {
				break;
			}
		}
		for (const auto& child : node.children()) {
			self(*child);
		}
	};
	visit(root);
}

void WorkspaceHost::runPlayHooks() const {
	std::shared_ptr<const std::vector<Entry<PlayHook>>> hooks;
	{
		std::scoped_lock lock(m_mutex);
		hooks = m_play_hooks;
	}
	for (const auto& entry : *hooks) {
		entry.fn();
	}
}

void WorkspaceHost::runCaptureHooks(IWorkspace& workspace, CapturePhase phase) const {
	std::shared_ptr<const std::vector<Entry<CaptureHook>>> hooks;
	{
		std::scoped_lock lock(m_mutex);
		hooks = m_capture_hooks;
	}
	// undone in reverse
	if (phase == CapturePhase::before) {
		for (const auto& entry : *hooks | std::views::reverse) {
			entry.fn(workspace, phase);
		}
	} else {
		for (const auto& entry : *hooks) {
			entry.fn(workspace, phase);
		}
	}
}

CaptureScope::CaptureScope(toast::Workspace& workspace) : m_workspace(workspace) {
	if (m_workspace.m_capture_depth++ == 0) {
		if (const auto* host = WorkspaceHost::current()) {
			host->runCaptureHooks(m_workspace.access(), CapturePhase::before);
		}
	}
}

CaptureScope::~CaptureScope() {
	if (--m_workspace.m_capture_depth == 0) {
		if (const auto* host = WorkspaceHost::current()) {
			host->runCaptureHooks(m_workspace.access(), CapturePhase::after);
		}
	}
}

}
