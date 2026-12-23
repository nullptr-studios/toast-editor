/**
 * @file WorkspaceHistoryState.cs
 * @author Xein
 * @date 04 Aug 2026
 * @brief The undo graph of one workspace, kept on the C# side as whole-scene snapshots
 * @ingroup editor_workspace
 */

using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using editor.Engine;
using Google.Protobuf;
using Proto.Events;

namespace editor.Workspace;

/**
 * @brief One revision in the history graph
 * @ingroup editor_workspace
 */
public sealed class WorkspaceHistoryRevision {
	public required ulong Id { get; init; }
	public required ulong Sequence { get; init; }
	public required IReadOnlyList<ulong> Parents { get; init; }
	public required ByteString Snapshot { get; init; }
	public string NodeUid { get; init; } = "";
	public string NodeName { get; init; } = "";
	public HistoryOperation Operation { get; init; }
	public string Subject { get; init; } = "";
	public string PreviousValue { get; init; } = "";
	public string CurrentValue { get; init; } = "";
}

/**
 * @brief Undo/redo for one workspace, as a branching graph of snapshots
 *
 * The engine doesn't keep undo history. Every edit it makes sends WorkspaceHistoryCommitted with the
 * serialized workspace before and after; this class turns those into revisions. Moving around the
 * graph (undo, redo, checkout) sends the target snapshot back in WorkspaceApplyHistorySnapshot, and the
 * engine replaces the scene with it. Editing after an undo starts a new branch instead of throwing the
 * redo path away, which is what the History panel draws.
 *
 * Cherry-pick and merge are three-way: the engine gets base, current and incoming snapshots
 * (WorkspacePrepareHistoryMerge), merges them, and answers with a snapshot or, if fields conflict, a
 * WorkspaceHistoryConflicts that HistoryConflictWindow resolves.
 *
 * Only one apply or merge is in flight at a time (`IsBusy`). If a commit arrives whose "before" snapshot
 * doesn't match the current revision, history gives up and marks itself unavailable rather than guess.
 *
 * Dirty tracking compares the current snapshot with the last saved one, so undoing back to the saved
 * state clears the tab's modified marker.
 * @mainthread
 * @ingroup editor_workspace
 */
public partial class WorkspaceHistoryState : ObservableObject {
	private readonly Dictionary<ulong, WorkspaceHistoryRevision> m_revisions = [];

	[ObservableProperty] private bool m_available;
	[ObservableProperty] private ulong m_currentRevision;
	[ObservableProperty] private bool m_isBusy;
	[ObservableProperty] private bool m_isDirty;
	private ulong m_nextRequest = 1;
	private ulong m_nextRevision = 1;
	private ulong m_nextSequence = 1;
	private PendingApply? m_pendingApply;
	private PendingMerge? m_pendingMerge;
	private ByteString? m_savedSnapshot;
	private bool m_forceUnsaved;
	[ObservableProperty] private bool m_transactionOpen;
	[ObservableProperty] private string m_unavailableReason = "Loading history…";

	/**
	 * @brief Creates an empty history; call RequestInitial() to fill it
	 * @param workspaceHandle Engine workspace this history belongs to
	 */
	public WorkspaceHistoryState(ulong workspaceHandle) {
		WorkspaceHandle = workspaceHandle;
	}

	public ulong WorkspaceHandle { get; }
	public IReadOnlyCollection<WorkspaceHistoryRevision> Revisions => m_revisions.Values;
	public event Action? Changed;

	public void RequestInitial() {
		Events.Send(new RequestWorkspaceHistory { WorkspaceHandle = WorkspaceHandle });
	}

	/**
	 * @brief Creates the root revision from the engine's first snapshot
	 *
	 * Ignored once revisions exist. If the engine says history isn't available for this workspace, the
	 * reason is shown instead.
	 * @param initial The engine's reply
	 */
	public void AcceptInitial(WorkspaceHistoryInitialSnapshot initial) {
		if (initial.WorkspaceHandle != WorkspaceHandle || m_revisions.Count != 0) return;
		Available = initial.Available;
		UnavailableReason = initial.Available ? "" : initial.UnavailableReason;
		if (!initial.Available || initial.Snapshot.IsEmpty) {
			Changed?.Invoke();
			return;
		}

		var revision = new WorkspaceHistoryRevision {
			Id = m_nextRevision++,
			Sequence = m_nextSequence++,
			Parents = [],
			Snapshot = initial.Snapshot,
			Operation = 0,
			Subject = "Initial state"
		};
		m_revisions.Add(revision.Id, revision);
		CurrentRevision = revision.Id;
		m_savedSnapshot = initial.InitiallySaved && !m_forceUnsaved ? revision.Snapshot : null;
		RefreshDirty();
		Changed?.Invoke();
	}

	/**
	 * @brief Adds a revision for an edit the engine just made, as a child of the current revision
	 *
	 * Ignored while busy: snapshots the engine applies for us don't count as edits.
	 * @param commit Before/after snapshots and a description of the change
	 */
	public void AcceptCommit(WorkspaceHistoryCommitted commit) {
		if (commit.WorkspaceHandle != WorkspaceHandle || !Available || IsBusy) return;
		if (!m_revisions.TryGetValue(CurrentRevision, out var current)) return;
		// the engine's "before" must be exactly where we think we are; anything else means an edit slipped
		// past history (or one was lost), and every later undo would restore the wrong scene
		if (!current.Snapshot.Equals(commit.BeforeSnapshot)) {
			Available = false;
			UnavailableReason = "History lost synchronization with the workspace";
			Changed?.Invoke();
			return;
		}

		var revision = new WorkspaceHistoryRevision {
			Id = m_nextRevision++,
			Sequence = m_nextSequence++,
			Parents = [CurrentRevision],
			Snapshot = commit.AfterSnapshot,
			NodeUid = commit.NodeUid,
			NodeName = commit.NodeName,
			Operation = commit.Operation,
			Subject = commit.Subject,
			PreviousValue = commit.PreviousValue,
			CurrentValue = commit.CurrentValue
		};
		m_revisions.Add(revision.Id, revision);
		CurrentRevision = revision.Id;
		RefreshDirty();
		Changed?.Invoke();
	}

	/**
	 * @brief Marks an inspector transaction (a slider drag, say) as open or closed, navigation is blocked while open
	 * @param open New state
	 */
	public void SetTransactionOpen(bool open) {
		if (TransactionOpen == open) return;
		TransactionOpen = open;
		Changed?.Invoke();
	}

	/**
	 * @brief Records the snapshot the engine just saved, so returning to it reads as clean
	 * @param canonicalSnapshot Snapshot from WorkspaceSaveCompleted
	 */
	public void MarkSaved(ByteString canonicalSnapshot) {
		m_forceUnsaved = false;
		m_savedSnapshot = canonicalSnapshot;
		RefreshDirty();
		Changed?.Invoke();
	}

	/**
	 * @brief Goes to the first parent of the current revision
	 * @return False if there's nothing to undo or history is busy
	 */
	public bool Undo() {
		if (!CanNavigate() || !m_revisions.TryGetValue(CurrentRevision, out var current) || current.Parents.Count == 0)
			return false;
		return ApplyExisting(current.Parents[0]);
	}

	public void MarkUnsaved() {
		m_forceUnsaved = true;
		m_savedSnapshot = null;
		RefreshDirty();
		Changed?.Invoke();
	}

	/**
	 * @brief Goes to the newest child of the current revision, so redo follows the latest branch
	 * @return False if there's no child or history is busy
	 */
	public bool Redo() {
		if (!CanNavigate()) return false;
		var child = m_revisions.Values
			.Where(r => r.Parents.Contains(CurrentRevision))
			.MaxBy(r => r.Sequence);
		return child is not null && ApplyExisting(child.Id);
	}

	/**
	 * @brief Jumps to any revision
	 * @param revision Target id
	 * @return False if it's already current or history is busy
	 */
	public bool Checkout(ulong revision) {
		return revision != CurrentRevision && CanNavigate() && ApplyExisting(revision);
	}

	/**
	 * @brief Re-applies one revision's change on top of the current revision
	 *
	 * Three-way merge with the revision's parent as base. Not allowed for the initial state, merges, or
	 * anything with more than one parent.
	 * @param revision Revision to pick
	 * @return False if not allowed or busy
	 */
	public bool CherryPick(ulong revision) {
		if (!CanNavigate() || !m_revisions.TryGetValue(revision, out var source) || source.Parents.Count != 1 ||
		    (int)source.Operation is 0 or 15) return false;
		return PrepareMerge(source.Parents[0], source.Id, false);
	}

	/**
	 * @brief Merges another branch into the current revision, using their newest common ancestor as base
	 * @param revision Tip of the other branch
	 * @return False if there's no common ancestor, the target is an ancestor already, or history is busy
	 */
	public bool Merge(ulong revision) {
		if (!CanNavigate() || revision == CurrentRevision || !m_revisions.ContainsKey(revision)) return false;
		var @base = CommonAncestor(CurrentRevision, revision);
		return @base != 0 && @base != revision && PrepareMerge(@base, revision, true);
	}

	private bool CanNavigate() {
		return Available && !TransactionOpen && !IsBusy && m_revisions.ContainsKey(CurrentRevision);
	}

	/**
	 * @brief Sends an existing revision's snapshot to the engine and waits for the answer
	 * @param revision Target id
	 * @return False if the id is unknown
	 */
	private bool ApplyExisting(ulong revision) {
		if (!m_revisions.TryGetValue(revision, out var target)) return false;
		var request = m_nextRequest++;
		m_pendingApply = new PendingApply(request, revision, null, default, "", null);
		IsBusy = true;
		Changed?.Invoke();
		Events.Send(new WorkspaceApplyHistorySnapshot {
			WorkspaceHandle = WorkspaceHandle,
			Request = request,
			Snapshot = target.Snapshot
		});
		return true;
	}

	/**
	 * @brief Sends base, current and incoming snapshots for a three-way merge
	 * @param baseRevision   Common base
	 * @param sourceRevision Incoming side
	 * @param isMerge        True for merge (two parents), false for cherry-pick (one)
	 * @return False if any revision is missing
	 */
	private bool PrepareMerge(ulong baseRevision, ulong sourceRevision, bool isMerge) {
		if (!m_revisions.TryGetValue(baseRevision, out var @base) ||
		    !m_revisions.TryGetValue(CurrentRevision, out var current) ||
		    !m_revisions.TryGetValue(sourceRevision, out var source)) return false;
		var request = m_nextRequest++;
		m_pendingMerge = new PendingMerge(request, sourceRevision, isMerge);
		IsBusy = true;
		Changed?.Invoke();
		Events.Send(new WorkspacePrepareHistoryMerge {
			WorkspaceHandle = WorkspaceHandle,
			Request = request,
			IsMerge = isMerge,
			BaseSnapshot = @base.Snapshot,
			CurrentSnapshot = current.Snapshot,
			IncomingSnapshot = source.Snapshot
		});
		return true;
	}

	/**
	 * @brief Takes the merged snapshot and applies it as a new revision
	 *
	 * Stays busy across both round trips: merge-prepared, then snapshot-applied. A failed or canceled
	 * merge, or one that changes nothing, just clears the busy flag.
	 * @param result The engine's merge result
	 */
	public void AcceptMergePrepared(WorkspaceHistoryMergePrepared result) {
		if (result.WorkspaceHandle != WorkspaceHandle || m_pendingMerge is not { } pending ||
		    pending.Request != result.Request)
			return;
		m_pendingMerge = null;
		if (!result.Success || result.Snapshot.IsEmpty) {
			IsBusy = false;
			Changed?.Invoke();
			return;
		}

		if (m_revisions.TryGetValue(CurrentRevision, out var current) && current.Snapshot.Equals(result.Snapshot)) {
			IsBusy = false;
			Changed?.Invoke();
			return;
		}

		// the revision isn't created yet: PendingApply carries everything needed so AcceptSnapshotApplied
		// can create it only once the engine has actually applied the merged scene
		var parents = pending.IsMerge
			? new[] { CurrentRevision, pending.SourceRevision }
			: new[] { CurrentRevision };
		var request = m_nextRequest++;
		var operation = (HistoryOperation)(pending.IsMerge ? 15 : 14);
		m_pendingApply = new PendingApply(request, null, result.Snapshot, operation,
			pending.IsMerge ? "Merge" : "Cherry-pick", parents);
		Events.Send(new WorkspaceApplyHistorySnapshot {
			WorkspaceHandle = WorkspaceHandle,
			Request = request,
			Snapshot = result.Snapshot
		});
	}

	/**
	 * @brief Finishes an apply: moves to the existing revision, or creates the cherry-pick/merge revision
	 * @param result The engine's reply; a failure leaves the current revision as it was
	 */
	public void AcceptSnapshotApplied(WorkspaceHistorySnapshotApplied result) {
		if (result.WorkspaceHandle != WorkspaceHandle || m_pendingApply is not { } pending ||
		    pending.Request != result.Request)
			return;
		m_pendingApply = null;
		IsBusy = false;
		if (!result.Success) {
			Changed?.Invoke();
			return;
		}

		if (pending.ExistingRevision is { } existing) {
			CurrentRevision = existing;
		} else if (pending.Snapshot is { } snapshot && pending.Parents is { } parents) {
			var revision = new WorkspaceHistoryRevision {
				Id = m_nextRevision++,
				Sequence = m_nextSequence++,
				Parents = parents,
				Snapshot = snapshot,
				Operation = pending.Operation,
				Subject = pending.Subject
			};
			m_revisions.Add(revision.Id, revision);
			CurrentRevision = revision.Id;
		}

		RefreshDirty();
		Changed?.Invoke();
	}

	/**
	 * @brief Returns the newest revision that's an ancestor of both (by sequence), or 0
	 * @param left  One revision (the current one)
	 * @param right The other
	 * @return Merge base id, or 0 if none
	 */
	private ulong CommonAncestor(ulong left, ulong right) {
		var leftAncestors = Ancestors(left);
		return Ancestors(right)
			.Where(leftAncestors.Contains)
			.Select(id => m_revisions[id])
			.MaxBy(r => r.Sequence)?.Id ?? 0;
	}

	/**
	 * @brief Collects @p revision and its ancestors with a depth-first walk
	 *
	 * Watch out: the loop condition stops the whole walk the first time it pops an id it has already seen,
	 * instead of skipping it. After a merge (two paths to the same ancestor) this can leave ancestors out,
	 * and CommonAncestor() may then pick a newer-than-ideal base or none.
	 * @param revision Start revision
	 * @return The ancestor set, including @p revision
	 */
	private HashSet<ulong> Ancestors(ulong revision) {
		var result = new HashSet<ulong>();
		var stack = new Stack<ulong>();
		stack.Push(revision);
		while (stack.TryPop(out var id) && result.Add(id) && m_revisions.TryGetValue(id, out var item))
			foreach (var parent in item.Parents)
				stack.Push(parent);
		return result;
	}

	private void RefreshDirty() {
		IsDirty = !m_revisions.TryGetValue(CurrentRevision, out var current) ||
			m_savedSnapshot is null || !current.Snapshot.Equals(m_savedSnapshot);
	}

	/**
	 * @brief An apply request in flight
	 * @param Request          Request id
	 * @param ExistingRevision Target revision for undo/redo/checkout, or null for a new merge revision
	 * @param Snapshot         Merged snapshot when creating a revision
	 * @param Operation        Cherry-pick (14) or merge (15)
	 * @param Subject          Label for the new revision
	 * @param Parents          Parents of the new revision
	 */
	private sealed record PendingApply(
		ulong Request,
		ulong? ExistingRevision,
		ByteString? Snapshot,
		HistoryOperation Operation,
		string Subject,
		IReadOnlyList<ulong>? Parents);

	/**
	 * @brief A merge request in flight
	 * @param Request        Request id
	 * @param SourceRevision Incoming revision
	 * @param IsMerge        Merge or cherry-pick
	 */
	private sealed record PendingMerge(ulong Request, ulong SourceRevision, bool IsMerge);
}
