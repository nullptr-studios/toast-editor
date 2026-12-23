/**
 * @file play_workspace.hpp
 * @author Xein
 * @date 06 Jul 2026
 *
 * @brief Play-in-editor: a workspace that runs the game on a copy of a scene
 *
 * @ingroup api_editor_native
 * @see @ref editor_manual_workspace
 */

#pragma once

#include "workspace.hpp"

#include <atomic>
#include <toast/world/tick_scheduler.hpp>

namespace toast {
/**
 * @brief A workspace that runs gameplay on a clone of an editing workspace's tree
 *
 * `toast_play_workspace` snapshots the source workspace as a prefab and
 * builds one of these from it, so play never touches the scene you're
 * editing. It runs the full gameplay lifecycle through its own
 * TickScheduler: `init` in the constructor, `begin` and `on_enable` on its
 * first active tick, then every frame:
 *
 * 1. `early_tick` phase
 * 2. extension play hooks (IWorkspaceHost::registerPlayHook)
 * 3. transform update
 * 4. `tick` phase
 * 5. the editor's own Workspace::tick() for camera, gizmo and inspector
 *
 * `fixed_tick` and the late phases come from fixedTick() and lateTick().
 * Gameplay runs only while this is the active workspace and not paused,
 * so switching tabs freezes the game.
 *
 * While any play workspace exists, editing workspaces stop receiving
 * events (see exists()), and history is off for this one.
 *
 * @ingroup api_editor_native
 */
class PlayWorkspace : public Workspace {
public:
	/**
	 * @brief Instantiates the prefab as a new world root and runs `init` on it
	 * @param handle  Workspace handle from the app
	 * @param prefab  Snapshot of the source workspace; copied, so the caller can free it
	 * @param mode    PlayMode::play or PlayMode::simulate; set before `init` runs, so scripts see it from the start
	 */
	PlayWorkspace(UID handle, assets::Prefab& prefab, PlayMode mode = PlayMode::play);

	/// Waits for low-priority game jobs to finish, then tears the tree down and sends `SceneChanged`
	~PlayWorkspace() override;

	/**
	 * @brief Returns the tab name
	 * @return The root node's name, same as Workspace
	 */
	auto name() -> std::string override;

	/**
	 * @brief Orders `from` before `to` in the tick schedule; the schedule is rebuilt next tick
	 * @param from  Node that ticks first
	 * @param to    Node that ticks after
	 */
	void registerDependency(Node& from, Node& to) override;

	/**
	 * @brief Removes an ordering added by registerDependency()
	 * @param from  Node that ticked first
	 * @param to    Node that ticked after
	 */
	void unregisterDependency(Node& from, Node& to) override;

	/**
	 * @brief Keeps two nodes out of the same parallel batch
	 * @param first   One node
	 * @param second  The other
	 */
	void registerInteraction(Node& first, Node& second) override;

	/// A node was spawned at runtime: rebuild the schedule before the next frame's phases, thread-safe
	void scheduleChanged() noexcept override { m_schedule_dirty = true; }

	/// Runs `early_tick`, play hooks, transforms and `tick`, then the editor tick when active
	void tick() override;
	/// Runs one fixed step of `fixed_tick` when started, active and not paused
	void fixedTick() override;
	/// Runs `late_fixed_tick` then `late_tick` when started, active and not paused
	void lateTick() override;

	/**
	 * @brief Answers every participation question (rendering, physics, gameplay) the same way
	 * @param use  Ignored
	 * @return True only while this is the active workspace
	 */
	[[nodiscard]]
	auto participatesIn(NodeOwnerParticipation use) const noexcept -> bool override;

	/**
	 * @brief Play workspaces always take events, active or not
	 * @return True
	 */
	[[nodiscard]]
	auto receivesEvents() const noexcept -> bool override {
		return true;
	}

	/**
	 * @brief Tells the engine whether game time moves
	 * @return False while paused
	 */
	auto isAdvancing() noexcept -> bool override { return !paused(); }

	/**
	 * @brief Tells nodes whether this is Play or Simulate
	 * @return The mode passed to the constructor; pausing doesn't change it
	 */
	[[nodiscard]]
	auto playMode() const noexcept -> PlayMode override {
		return m_mode;
	}

	/**
	 * @brief Returns the pause state set by `WorkspacePause`
	 * @return True while paused
	 * @threadsafe
	 */
	[[nodiscard]]
	auto paused() const noexcept -> bool {
		return m_paused.load(std::memory_order_acquire);
	}

	/**
	 * @brief Returns whether any play workspace is alive
	 * @return True from construction to destruction of at least one
	 * @threadsafe
	 */
	[[nodiscard]]
	static auto exists() noexcept -> bool {
		return s_instances.load(std::memory_order_acquire) > 0;
	}

protected:
	/**
	 * @brief Turns off editing-only behavior such as outlines, gizmos and history
	 * @return True
	 */
	[[nodiscard]]
	auto isPlaying() const -> bool override {
		return true;
	}

private:
	static inline std::atomic<int> s_instances = 0;    ///< Live play workspaces; read by exists()

	TickScheduler m_scheduler;                         ///< Phase schedule and lifecycle runner
	std::atomic<bool> m_paused = false;                ///< Set by `WorkspacePause`
	PlayMode m_mode = PlayMode::play;                  ///< Play or simulate; fixed for the workspace's life
	bool m_started = false;                            ///< `begin` and `on_enable` have run
	/// Rebuild the schedule before the next phase
	std::atomic<bool> m_schedule_dirty = true;    // scripts register dependencies from init(), possibly on a loader thread
	/// Collects every live node and recomputes the tick schedule
	void computeSchedule();
};
}
