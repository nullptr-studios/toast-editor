/**
 * @file workspace_host_impl.hpp
 * @author Xein
 * @date 15 Dec 2026
 *
 * @brief The editor's own implementation of editor::IWorkspaceHost
 *
 * @ingroup api_editor_native
 */

#pragma once

#include "capture_hooks.hpp"
#include "workspace_host.hpp"

#include <atomic>
#include <memory>
#include <mutex>
#include <vector>

namespace toast {
class Workspace;
}

namespace editor {

/**
 * @brief The IWorkspaceHost the editor extension creates in `init` and provides as a service
 *
 * Registrations live in copy-on-write vectors: every register or unregister
 * builds a new vector under `m_mutex` and swaps the shared pointer, and
 * readers grab the pointer under the same lock and then iterate without it.
 * So a tool can unregister itself (or another) from inside a callback and
 * the loop in progress keeps going over the old list.
 *
 * The editor's own code reaches the host through current() rather than
 * `toast::services`, which skips the service lookup on hot paths.
 *
 * @ingroup api_editor_native
 */
class WorkspaceHost final : public IWorkspaceHost, public ICaptureHooks {
public:
	/// Looks up a workspace by handle; the extension passes its own `find`
	using Finder = std::function<toast::Workspace*(u64)>;

	/**
	 * @brief Creates the host with a fresh instance() id (steady clock ticks XOR the object's address)
	 * @param find  Handle lookup into the extension's workspace map
	 */
	explicit WorkspaceHost(Finder find);

	/**
	 * @brief Returns the host installed by the editor extension
	 * @return The host, or null before init and after unload
	 * @threadsafe
	 */
	[[nodiscard]]
	static auto current() noexcept -> WorkspaceHost*;

	/**
	 * @brief Sets what current() returns
	 * @param host  The host, or null on unload
	 * @threadsafe
	 */
	static void install(WorkspaceHost* host) noexcept;

	[[nodiscard]]
	auto instance() const -> u64 override {
		return m_instance;
	}

	[[nodiscard]]
	auto active() -> IWorkspace* override;

	[[nodiscard]]
	auto find(u64 handle) -> IWorkspace* override;

	void registerTool(IWorkspaceTool* tool) override;
	void unregisterTool(IWorkspaceTool* tool) override;

	auto registerPreviewTicker(PreviewTicker ticker) -> u64 override;
	auto registerPlayHook(PlayHook hook) -> u64 override;
	void unregister(u64 id) override;

	void setRulerSnapStep(float step) override;

	auto registerCaptureHook(CaptureHook hook) -> u64 override;
	void unregisterCaptureHook(u64 id) override;

	/**
	 * @brief Returns the current tool list
	 * @return A snapshot that stays valid even if tools register or unregister while you iterate
	 * @threadsafe
	 */
	[[nodiscard]]
	auto tools() const -> std::shared_ptr<const std::vector<IWorkspaceTool*>>;

	/**
	 * @brief Walks the tree depth first and lets the first ticker that wants each node tick it
	 * @param root  Workspace root
	 */
	void tickPreviews(const toast::Node& root) const;

	/// Runs every play hook in registration order; called by PlayWorkspace::tick()
	void runPlayHooks() const;

	/**
	 * @brief Runs every capture hook, in reverse registration order for CapturePhase::before
	 * @param workspace  Workspace being read
	 * @param phase      Before or after the read
	 */
	void runCaptureHooks(IWorkspace& workspace, CapturePhase phase) const;

	/**
	 * @brief Returns the ruler tick spacing set by an extension
	 * @return Spacing in meters, 0.1 by default
	 * @threadsafe
	 */
	[[nodiscard]]
	auto rulerSnapStep() const noexcept -> float {
		return m_ruler_snap_step.load(std::memory_order_relaxed);
	}

private:
	/**
	 * @brief A registered callback with the id unregister() takes
	 * @tparam F  PreviewTicker, PlayHook or CaptureHook
	 */
	template<typename F>
	struct Entry {
		u64 id = 0;                                   ///< Id returned to the extension
		F fn;                                         ///< The callback
	};

	Finder m_find;                                  ///< Handle lookup from the extension
	u64 m_instance = 0;                             ///< Value of instance()
	std::atomic<float> m_ruler_snap_step {0.1f};    ///< Value of rulerSnapStep()
	mutable std::mutex m_mutex;                     ///< Guards swapping the four lists and `m_next_id`
	u64 m_next_id = 1;                              ///< Next id for tickers and hooks; shared so ids never collide
	/// Registered tools, copy-on-write
	std::shared_ptr<const std::vector<IWorkspaceTool*>> m_tools = std::make_shared<std::vector<IWorkspaceTool*>>();
	/// Registered preview tickers, copy-on-write
	std::shared_ptr<const std::vector<Entry<PreviewTicker>>> m_tickers = std::make_shared<std::vector<Entry<PreviewTicker>>>();
	/// Registered play hooks, copy-on-write
	std::shared_ptr<const std::vector<Entry<PlayHook>>> m_play_hooks = std::make_shared<std::vector<Entry<PlayHook>>>();
	/// Registered capture hooks
	std::shared_ptr<const std::vector<Entry<CaptureHook>>> m_capture_hooks = std::make_shared<std::vector<Entry<CaptureHook>>>();
};

/**
 * @brief Runs the capture hooks around a read of a workspace's live tree
 *
 * Open one before anything that turns live nodes into a prefab, and before
 * the updateTransforms() call that goes with it. Scopes nest: only the
 * outermost one per workspace calls the hooks.
 *
 * @ingroup api_editor_native
 * @mainthread
 */
class CaptureScope {
public:
	/**
	 * @brief Runs CapturePhase::before, unless another scope is open on @p workspace
	 * @param workspace  Workspace about to be read; must outlive the scope
	 */
	explicit CaptureScope(toast::Workspace& workspace);
	~CaptureScope();

	CaptureScope(const CaptureScope&) = delete;
	auto operator=(const CaptureScope&) -> CaptureScope& = delete;

private:
	toast::Workspace& m_workspace;
};

}
