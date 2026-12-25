/**
 * @file IdeService.cs
 * @author Xein
 * @date 25 Dec 2026
 * @brief Lets the plugins of code editors press the editor's buttons and see its state
 * @ingroup editor_ide
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Avalonia.Threading;
using editor.Engine;
using editor.Install;

namespace editor.Ide;

public interface IIdeCommands {
	IdeState IdeState { get; }

	string? IdePlay(bool simulate);

	string? IdePause(bool paused);
	void IdeStop();

	/**
	 * @brief Opens a scene, or goes to its tab, and starts the game in it
	 *
	 * Asks the user first if the tab has unsaved changes.
	 * @param uid       Uid of the `.tnode`
	 * @param simulate  Whether to keep the editor's camera
	 * @return null once it plays, or why it doesn't
	 */
	Task<string?> IdePlayScene(string uid, bool simulate);

	/**
	 * @brief Builds and reloads every extension, like F7
	 * @param started   Told what will be built
	 * @param progress  Told every step, on any thread
	 * @return null once they're loaded, or what went wrong
	 */
	Task<string?> IdeReloadExtensions(Action<IReadOnlyList<IdeExtension>> started, Action<IdeBuildEvent> progress);

	Task IdeAssetsChanged();
}

/**
 * @brief A server on 127.0.0.1 for as long as a project is open, see IdeProtocol
 *
 * `.toast/cache/ide.json` has the port and a token that's new every time; without it a connection is closed.
 * @mainthread
 * @ingroup editor_ide
 */
public sealed class IdeService : IDisposable {
	private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(200);

	private const int MaxClients = 8;

	private readonly IIdeCommands m_commands;
	private readonly string m_project;
	private readonly string m_infoPath;
	private readonly string m_token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
	private readonly TcpListener m_server = new(IPAddress.Loopback, 0);
	private readonly CancellationTokenSource m_closing = new();
	private readonly List<Client> m_clients = [];
	private readonly DispatcherTimer m_timer;
	private HierarchyFeed? m_hierarchy;

	private sealed class Client(TcpClient socket) {
		public readonly TcpClient Socket = socket;
		public readonly Channel<string> Out = Channel.CreateBounded<string>(1000);
		public IdeState? State;
		public bool WantsHierarchy;
		public IReadOnlyDictionary<string, IdeNode>? Nodes;
		public readonly ConcurrentQueue<IdeBuildEvent> Build = new();

		public void SendBuild() {
			var events = new List<IdeBuildEvent>();
			while (Build.TryDequeue(out var one)) events.Add(one);
			if (events.Count > 0) Send(IdeProtocol.Notification("extensions.build", new { events }));
		}

		public void Send(string message) {
			if (!Out.Writer.TryWrite(message)) Socket.Close();
		}
	}

	private IdeService(string projectPath, IIdeCommands commands) {
		m_commands = commands;
		m_project = projectPath;
		m_infoPath = Path.Combine(projectPath, ".toast", "cache", "ide.json");
		m_server.Start();
		try {
			WriteInfo();
		} catch {
			m_server.Stop();
			throw;
		}
		m_timer = new DispatcherTimer(s_interval, DispatcherPriority.Background, (_, _) => Update());
		m_timer.Start();
		_ = Accept();
	}

	private void WriteInfo() {
		Directory.CreateDirectory(Path.GetDirectoryName(m_infoPath)!);
		var info = new IdeInfo(IdeProtocol.Version, Environment.ProcessId, ((IPEndPoint)m_server.LocalEndpoint).Port, m_token, SdkManager.CurrentPath ?? "");
		File.WriteAllText(m_infoPath + ".tmp", IdeProtocol.Info(info));
		File.Move(m_infoPath + ".tmp", m_infoPath, true);
	}

	public static IdeService? Start(string projectPath, IIdeCommands commands) {
		try {
			return new IdeService(projectPath, commands);
		} catch (Exception e) when (e is SocketException or IOException or UnauthorizedAccessException) {
			Log.Warn($"Code editors can't connect to this editor: {e.Message}");
			return null;
		}
	}

	public void Dispose() {
		if (m_closing.IsCancellationRequested) return;
		m_closing.Cancel();
		m_timer.Stop();
		m_server.Stop();
		foreach (var client in m_clients.ToList()) client.Socket.Close();
		m_hierarchy?.Dispose();
		m_hierarchy = null;
		try {
			// another editor may have opened the project since
			if (File.ReadAllText(m_infoPath).Contains(m_token)) File.Delete(m_infoPath);
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			// the plugin checks that the process is alive
		}
	}

	private async Task Accept() {
		while (!m_closing.IsCancellationRequested) {
			TcpClient socket;
			try {
				socket = await m_server.AcceptTcpClientAsync(m_closing.Token);
			} catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) {
				return;
			}
			if (m_clients.Count >= MaxClients) socket.Close();
			else _ = Serve(new Client(socket));
		}
	}

	private async Task Serve(Client client) {
		m_clients.Add(client);
		try {
			client.Socket.NoDelay = true;
			await using var stream = client.Socket.GetStream();
			using var reader = new StreamReader(stream, new UTF8Encoding(false));
			if (!await Greet(client, reader, stream)) return;
			var writing = Write(client, stream);
			while (await ReadLine(reader) is { } line)
				// not awaited
				if (IdeProtocol.Parse(line) is { } request) _ = Handle(client, request);
			client.Out.Writer.TryComplete();
			await writing;
		} catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException or InvalidDataException) {
			// it left
		} finally {
			client.Out.Writer.TryComplete();
			client.Socket.Close();
			m_clients.Remove(client);
			UpdateFeed();
		}
	}

	private async Task<bool> Greet(Client client, StreamReader reader, NetworkStream stream) {
		var line = await ReadLine(reader).WaitAsync(TimeSpan.FromSeconds(5), m_closing.Token).ContinueWith(task => task.IsCompletedSuccessfully ? task.Result : null);
		var hello = line is null ? null : IdeProtocol.Parse(line);
		var known = hello is { Method: "hello", Id: not null } && IdeProtocol.IsToken(hello.Value.Text("token"), m_token);
		var answer = known
			? IdeProtocol.Result(hello!.Value.Id!.Value, new { project = m_project, version = IdeProtocol.Version })
			: IdeProtocol.Error(hello?.Id, "Wrong token");
		await stream.WriteAsync(Encoding.UTF8.GetBytes(answer + "\n"), m_closing.Token);
		if (known) Update();
		return known;
	}

	private static async Task<string?> ReadLine(StreamReader reader) {
		// StreamReader.ReadLineAsync has no limit
		var line = new StringBuilder();
		var one = new char[1];
		while (await reader.ReadAsync(one, 0, 1) == 1) {
			if (one[0] == '\n') return line.ToString();
			if (line.Length >= IdeProtocol.MaxLine) throw new InvalidDataException();
			line.Append(one[0]);
		}
		return null;
	}

	private async Task Write(Client client, NetworkStream stream) {
		try {
			await foreach (var message in client.Out.Reader.ReadAllAsync(m_closing.Token))
				await stream.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), m_closing.Token);
		} catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException) {
			client.Socket.Close();
		}
	}

	private async Task Handle(Client client, IdeProtocol.Request request) {
		string? problem = null;
		try {
			switch (request.Method) {
				case "play":
					problem = request.Text("mode") switch {
						"play" => m_commands.IdePlay(false),
						"simulate" => m_commands.IdePlay(true),
						_ => "The mode is play or simulate"
					};
					break;
				case "pause": problem = m_commands.IdePause(request.Flag("paused")); break;
				case "stop": m_commands.IdeStop(); break;
				case "scene.play":
					problem = (request.Text("scene"), request.Text("mode")) switch {
						({ } scene, "play") => await m_commands.IdePlayScene(scene, false),
						({ } scene, "simulate") => await m_commands.IdePlayScene(scene, true),
						(null, _) => "The scene is missing",
						_ => "The mode is play or simulate"
					};
					break;
				case "extensions.reload":
					problem = await m_commands.IdeReloadExtensions(
						extensions => client.Send(IdeProtocol.Notification("extensions.build", new { extensions })), client.Build.Enqueue);
					client.SendBuild();
					break;
				case "assets.changed": await m_commands.IdeAssetsChanged(); break;
				case "hierarchy.subscribe":
					client.WantsHierarchy = request.Flag("on");
					client.Nodes = null;
					UpdateFeed();
					break;
				default: problem = $"There's no {request.Method}"; break;
			}
		} catch (Exception e) {
			Log.Error($"A code editor asked for {request.Method} and it failed: {e}");
			problem = e.Message;
		}
		if (request.Id is not { } id) return;
		client.Send(problem is null ? IdeProtocol.Result(id, true) : IdeProtocol.Error(id, problem));
	}

	private void UpdateFeed() {
		var wanted = !m_closing.IsCancellationRequested && m_clients.Any(client => client.WantsHierarchy);
		if (wanted) {
			m_hierarchy ??= new HierarchyFeed();
			return;
		}
		m_hierarchy?.Dispose();
		m_hierarchy = null;
	}

	private void Update() {
		if (m_clients.Count == 0) return;
		var state = m_commands.IdeState;
		var nodes = m_hierarchy?.Nodes;
		foreach (var client in m_clients.ToList()) {
			if (client.State != state) client.Send(IdeProtocol.Notification("state", state));
			client.State = state;
			client.SendBuild();
			if (!client.WantsHierarchy || nodes is null || ReferenceEquals(client.Nodes, nodes)) continue;
			if (IdeProtocol.Changes(client.Nodes, nodes) is { } changes) client.Send(changes);
			client.Nodes = nodes;
		}
	}
}
