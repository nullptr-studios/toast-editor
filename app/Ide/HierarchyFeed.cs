/**
 * @file HierarchyFeed.cs
 * @author Xein
 * @date 25 Dec 2026
 * @brief Keeps the node tree of the open workspace for the plugins that show it
 * @ingroup editor_ide
 */

using System;
using System.Collections.Generic;
using editor.Engine;
using Proto.Events;

namespace editor.Ide;

public sealed class HierarchyFeed : IDisposable {
	private readonly object m_mutex = new();
	private readonly Listener m_listener = new();
	private UpdateHierarchyData? m_latest;
	private IReadOnlyDictionary<string, IdeNode>? m_nodes;

	public HierarchyFeed() {
		m_listener.Subscribe<UpdateHierarchyData>(Set);
		m_listener.Subscribe<HierarchyNodesEnabled>(SetEnabled);
		Events.Send(new RequestHierarchyUpdate());
	}

	public void Dispose() => m_listener.Dispose();

	private void Set(UpdateHierarchyData data) {
		lock (m_mutex) {
			m_latest = data;
			m_nodes = null;
		}
	}

	private void SetEnabled(HierarchyNodesEnabled data) {
		lock (m_mutex) {
			if (m_latest?.Root is not { } root || m_latest.WorkspaceHandle != data.WorkspaceHandle) return;
			foreach (var change in data.Nodes) {
				var node = change.Path.Count > 0 && change.Path[0] == root.Uid ? root : null;
				for (var i = 1; i < change.Path.Count && node is not null; i++) {
					HierarchyElement? next = null;
					foreach (var child in node.Children)
						if (child.Uid == change.Path[i]) next = child;
					node = next;
				}
				if (node is not null) node.Enabled = change.Enabled;
			}
			m_nodes = null;
		}
	}

	public IReadOnlyDictionary<string, IdeNode>? Nodes {
		get {
			lock (m_mutex) {
				if (m_latest is null) return null;
				return m_nodes ??= Flatten(m_latest.IsEmpty ? null : m_latest.Root);
			}
		}
	}
	
	public static IReadOnlyDictionary<string, IdeNode> Flatten(HierarchyElement? root) {
		var nodes = new Dictionary<string, IdeNode>();
		var seen = new Dictionary<string, int>();
		var pending = new Stack<(HierarchyElement Node, string? Parent, int Index)>();
		if (root is not null) pending.Push((root, null, 0));
		while (pending.TryPop(out var next)) {
			var (node, parent, index) = next;
			var count = seen.GetValueOrDefault(node.Uid);
			seen[node.Uid] = count + 1;
			var id = count == 0 ? node.Uid : $"{node.Uid}#{count}";
			nodes[id] = new IdeNode(id, node.Uid, parent, index, node.Name, node.Type, node.Enabled, node.Scripts.Count == 0 ? null : string.Join('\n', node.Scripts));
			for (var i = node.Children.Count - 1; i >= 0; i--) pending.Push((node.Children[i], id, i));
		}
		return nodes;
	}
}
