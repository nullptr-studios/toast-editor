/**
 * @file IdeProtocol.cs
 * @author Xein
 * @date 25 Dec 2026
 * @brief Messages between the editor and the plugins of code editors
 * @ingroup editor_ide
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace editor.Ide;

/**
 * @brief What `.toast/cache/ide.json` says: how to reach the editor that has the project open
 * @param Version  Version of the protocol, a plugin ignores the ones it doesn't know
 * @param Pid      The editor, to tell a file left behind by a crash
 * @param Port     TCP port on 127.0.0.1
 * @param Token    What a client has to send in `hello`
 * @param Sdk      Folder of the SDK in use
 * @ingroup editor_ide
 */
public sealed record IdeInfo(int Version, int Pid, int Port, string Token, string Sdk);

/**
 * @brief What the editor is playing
 * @param Mode      `stopped`, `play`, `simulate` or `external`
 * @param Paused    Whether the game is paused
 * @param Debugger  Whether a debugger is attached
 * @param CanPlay   Whether there's a tab to play
 * @ingroup editor_ide
 */
public sealed record IdeState(string Mode, bool Paused, bool Debugger, bool CanPlay);

/**
 * @brief One node of the open workspace
 *
 * Instances of a prefab may repeat uids, so @p Id is the uid and, from the second node with it on, `#1`, `#2`...
 * @ingroup editor_ide
 */
public sealed record IdeNode(string Id, string Uid, string? Parent, int Index, string Name, string Type, bool Enabled, string? Scripts) {
	/** @brief The scripts as a list; the record keeps them joined so two nodes compare by value */
	[JsonIgnore] public string? Scripts { get; init; } = Scripts;
	[JsonPropertyName("scripts")] public string[] ScriptList => Scripts?.Split('\n') ?? [];
}

/**
 * @brief An extension that a reload builds
 * @param Id      Its id, IdeBuildEvent uses it
 * @param Name    Its name
 * @param Folder  Where it's built: compilers write paths that start here
 * @ingroup editor_ide
 */
public sealed record IdeExtension(string Id, string Name, string Folder);

/**
 * @brief One step of a reload, as the engine reports it
 * @param Extension  Id of the extension, empty for the reload as a whole
 * @param Stage      `build`, `unload`, `load`, `restore`, `done`, `failed` or `queued`
 * @param Fraction   How far the reload is, 0 to 1
 * @param Message    A line of the build's output, or what's going on
 * @ingroup editor_ide
 */
public sealed record IdeBuildEvent(string Extension, string Stage, float Fraction, string Message);

/**
 * @brief JSON-RPC 2.0 with one message per line
 *
 * | Method | Params | Result |
 * |---|---|---|
 * | `hello` | `token` | `project`, `version` |
 * | `play` | `mode`: `play` or `simulate` | `true` |
 * | `pause` | `paused` | `true` |
 * | `stop` | | `true` |
 * | `scene.play` | `scene`: uid of a `.tnode`, `mode`: `play` or `simulate` | `true` once it plays |
 * | `extensions.reload` | | `true` once they're built and loaded |
 * | `assets.changed` | | `true`; the editor looks for files that moved |
 * | `hierarchy.subscribe` | `on` | `true` |
 *
 * The last two take a while and may ask the user something, so other requests can be answered before them.
 *
 * The editor sends the notifications `state` (IdeState) and `hierarchy`
 * (`{"full": bool, "nodes": [IdeNode], "removed": [id]}`). Who asked for `extensions.reload` also gets
 * `extensions.build` until the answer: first `{"extensions": [IdeExtension]}`, then `{"events": [IdeBuildEvent]}`.
 * @ingroup editor_ide
 */
public static class IdeProtocol {
	public const int Version = 1;

	/** @brief Longest message a client may send, in characters */
	public const int MaxLine = 1 << 20;

	private static readonly JsonSerializerOptions s_options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

	/**
	 * @brief A request of a client
	 * @param Id      As it came, null for a notification
	 * @param Method  Name of the method
	 * @param Params  Its parameters, an undefined element if there are none
	 */
	public readonly record struct Request(JsonElement? Id, string Method, JsonElement Params) {
		public string? Text(string key) =>
			Params.ValueKind == JsonValueKind.Object && Params.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

		public bool Flag(string key) =>
			Params.ValueKind == JsonValueKind.Object && Params.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
	}

	/**
	 * @brief Reads a line
	 * @return null if it isn't a request
	 */
	public static Request? Parse(string line) {
		try {
			using var json = JsonDocument.Parse(line);
			var root = json.RootElement;
			if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String) return null;
			return new Request(
				root.TryGetProperty("id", out var id) ? id.Clone() : null, method.GetString()!, root.TryGetProperty("params", out var args) ? args.Clone() : default);
		} catch (JsonException) {
			return null;
		}
	}

	public static string Info(IdeInfo info) => JsonSerializer.Serialize(info, s_options);

	public static string Result(JsonElement id, object result) => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, s_options);

	public static string Error(JsonElement? id, string message) =>
		JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32000, message } }, s_options);

	public static string Notification(string method, object args) =>
		JsonSerializer.Serialize(new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = args }, s_options);

	public static string Stage(int stage) => stage switch {
		0 => "build",
		1 => "unload",
		2 => "load",
		3 => "restore",
		4 => "done",
		5 => "failed",
		6 => "queued",
		_ => "unknown"
	};

	public static bool IsToken(string? sent, string token) =>
		sent is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(token));

	/**
	 * @brief The `hierarchy` notification that turns @p before into @p after
	 * @param before  What the client has, null if nothing
	 * @param after   The nodes now
	 * @return null if nothing changed
	 */
	public static string? Changes(IReadOnlyDictionary<string, IdeNode>? before, IReadOnlyDictionary<string, IdeNode> after) {
		var nodes = before is null ? after.Values.ToList() : after.Values.Where(node => !before.TryGetValue(node.Id, out var old) || old != node).ToList();
		var removed = before is null ? [] : before.Keys.Where(id => !after.ContainsKey(id)).ToList();
		if (before is not null && nodes.Count == 0 && removed.Count == 0) return null;
		return Notification("hierarchy", new { full = before is null, nodes, removed });
	}
}
