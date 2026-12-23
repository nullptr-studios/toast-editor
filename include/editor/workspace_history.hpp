/**
 * @file workspace_history.hpp
 * @author Xein
 * @date 08 Dec 2026
 *
 * @brief The engine half of undo/redo: snapshots, transactions and three-way merges
 *
 * @ingroup api_editor_native
 * @see @ref editor_manual_workspace
 */

#pragma once

#include "workspace_events.hpp"

#include <functional>
#include <memory>
#include <toast/assets/prefab.hpp>

namespace toast {

/**
 * @brief Records undo steps for one workspace as before/after snapshots of the whole tree
 *
 * The History panel's revision graph (undo, redo, branches, checkout) lives
 * in the C# app. The engine side is deliberately dumb: it captures the tree
 * as a binary editor prefab before and after each change and ships both in
 * a `WorkspaceHistoryCommitted` event. Undo is the app sending the older
 * snapshot back with `WorkspaceApplyHistorySnapshot`, and the workspace
 * rebuilds its tree from it. Whole-tree snapshots are simple and always
 * correct, at the cost of serializing the scene twice per edit, which you
 * feel on very large scenes.
 *
 * A step is a transaction. At most one is open. There are two ways in:
 *
 * - begin() / commit() / cancel() with an id, driven by the app's
 *   `WorkspaceHistoryTransaction` events around a long Inspector drag.
 * - beginAtomic() / finishAtomic(), used by Workspace::recordHistory() around
 *   one edit. If a transaction is already open for the same node and
 *   subject, the edit joins it instead of starting a new step.
 *
 * Play workspaces create the history with `available = false`, which turns
 * every call into a no-op and makes the panel show "History is unavailable
 * during play mode".
 *
 * Every method runs on the engine tick thread; there's no locking.
 *
 * @ingroup api_editor_native
 */
class EDITOR_API WorkspaceHistory {
public:
	using Snapshot = assets::Prefab;                         ///< A whole tree, in editor-snapshot form
	using Capture = std::function<Snapshot()>;               ///< Snapshots the workspace's current tree
	using Restore = std::function<bool(const Snapshot&)>;    ///< Rebuilds the tree from a snapshot; false on failure

	                                                         /**
																													  * @brief Label of a step, shown in the History panel
																													  * @ingroup api_editor_native
																													  */
	struct Context {
		event::HistoryOperation operation = event::HistoryOperation::change_value;    ///< Kind of change
		UID node;                      ///< Node it's about; 0 lets commit() pick the first new node
		std::string node_name;         ///< Its name; looked up on commit when empty
		std::string subject;           ///< Label, e.g. "position changed"; same node and subject merge into one step
		std::string previous_value;    ///< Value before, as text
		std::string current_value;     ///< Value after, as text
	};

	/**
	 * @brief Creates the history for a workspace
	 * @param handle           Workspace handle, stamped on every event
	 * @param capture          Takes a snapshot
	 * @param restore          Applies a snapshot
	 * @param available        False for play workspaces
	 * @param initially_saved  The workspace came from a file, so the first snapshot is a clean state
	 */
	WorkspaceHistory(uint64_t handle, Capture capture, Restore restore, bool available, bool initially_saved);
	/// Out of line because PendingMerge is only complete in the .cpp
	~WorkspaceHistory();

	/**
	 * @brief Returns whether history is on for this workspace
	 * @return False for play workspaces
	 */
	[[nodiscard]]
	auto available() const noexcept -> bool {
		return m_available;
	}

	/**
	 * @brief Returns whether a step is open
	 * @return True between begin and commit or cancel
	 */
	[[nodiscard]]
	auto transactionOpen() const noexcept -> bool {
		return m_transaction.has_value();
	}

	/**
	 * @brief Returns whether a snapshot is being restored right now
	 * @return True inside apply() and cancel(); new steps are refused then
	 */
	[[nodiscard]]
	auto restoring() const noexcept -> bool {
		return m_restoring;
	}

	/**
	 * @brief Opens a step and takes the "before" snapshot
	 *
	 * Ignored if history is off, a restore is running or a step is already open.
	 *
	 * @param transaction  Id the app will commit or cancel with; 0 for an atomic step
	 * @param context      Label
	 */
	void begin(uint64_t transaction, Context context);

	/**
	 * @brief Closes the open step and sends `WorkspaceHistoryCommitted` if the tree changed
	 * @param transaction  Must match the open step's id; 0 commits whatever is open
	 */
	void commit(uint64_t transaction = 0);

	/**
	 * @brief Closes the open step and restores its "before" snapshot
	 * @param transaction  Must match the open step's id; 0 cancels whatever is open
	 */
	void cancel(uint64_t transaction = 0);

	/**
	 * @brief Starts a one-edit step, or folds the edit into the step that's open
	 *
	 * If an app transaction is open for a different node or subject, it's
	 * committed first and a new step starts. If it's for the same one, the
	 * edit joins it: the first edit's previous value is kept and the current
	 * value is updated.
	 *
	 * @param context  Label for this edit
	 * @return True if this call opened the step and must close it with finishAtomic(true)
	 */
	auto beginAtomic(Context context) -> bool;

	/**
	 * @brief Commits the step if beginAtomic() opened it
	 * @param owned  The value beginAtomic() returned
	 */
	void finishAtomic(bool owned);

	/**
	 * @brief Restores a snapshot for undo, redo or checkout, and answers with `WorkspaceHistorySnapshotApplied`
	 *
	 * Refused while a step is open, with "Finish the current inspector edit
	 * before navigating history".
	 *
	 * @param request  The app's request
	 */
	void apply(const event::WorkspaceApplyHistorySnapshot& request);

	/**
	 * @brief Starts a three-way merge for cherry-pick or merge
	 *
	 * Only one merge can be pending. Answers with `WorkspaceHistoryConflicts`
	 * or straight away with `WorkspaceHistoryMergePrepared`.
	 *
	 * @param request  Base, current and incoming snapshots
	 */
	void prepareMerge(const event::WorkspacePrepareHistoryMerge& request);

	/**
	 * @brief Finishes a pending merge with the user's conflict picks
	 * @param resolutions  The picks; a mismatched request id drops the pending merge silently
	 */
	void resolve(const event::WorkspaceResolveHistoryConflicts& resolutions);

	/// Sends `WorkspaceHistoryInitialSnapshot` with the current tree, the root of the app's graph
	void sendInitial() const;

private:
	/**
	 * @brief The open step
	 * @ingroup api_editor_native
	 */
	struct Transaction {
		uint64_t id = 0;                           ///< App transaction id, 0 for atomic
		Context context;                           ///< Label, updated as edits join
		std::shared_ptr<const Snapshot> before;    ///< Tree when the step opened
		bool observed_mutation = false;            ///< An atomic edit already joined; its previous value is the step's
	};

	struct PendingMerge;

	uint64_t m_handle = 0;                       ///< Workspace handle
	Capture m_capture;                           ///< Snapshot function
	Restore m_restore;                           ///< Restore function
	bool m_available = true;                     ///< History on
	bool m_initially_saved = false;              ///< First snapshot is clean
	bool m_restoring = false;                    ///< Inside a restore
	std::optional<Transaction> m_transaction;    ///< The open step, if any
	std::unique_ptr<PendingMerge> m_pending;     ///< The merge waiting for conflict picks, if any

	/**
	 * @brief Compares two snapshots by their binary form
	 * @param a  First snapshot
	 * @param b  Second snapshot
	 * @return True when they serialize to the same bytes
	 */
	[[nodiscard]]
	auto same(const Snapshot& a, const Snapshot& b) const -> bool;

	/**
	 * @brief Diffs the three snapshots node by node and collects conflicts
	 * @param request   App request id
	 * @param merge     Merge rather than cherry-pick
	 * @param base      Common ancestor
	 * @param current   The workspace's state
	 * @param incoming  The revision brought in
	 */
	void beginMerge(
	    uint64_t request, bool merge, std::shared_ptr<const Snapshot> base, std::shared_ptr<const Snapshot> current,
	    std::shared_ptr<const Snapshot> incoming
	);
};

}
