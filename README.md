# Toast Editor

The editor for Toast Engine. Toast Engine is a build-your-own, modular game engine
framework. The core gives you the world, events, assets, scripting and
tooling. You plug in or write the renderer, input, physics and UI, so you
control everything that happens in a frame.

![A lit voxel level open in the editor: the Hierarchy on the left, the viewport in the middle and the Inspector on the right](docs/images/editor.png)

The editor is a C# [Avalonia](https://avaloniaui.net) app that loads the
native engine in the same process, plus a native C++ extension that works on
the engine's world from the inside. It doesn't depend on any renderer or
gameplay extension: whatever extensions your project lists, the editor shows
their node types and assets, their settings, their viewport.

## Features

- **Start window and SDK manager.** Recent projects; new projects from a
  template; engine SDKs, either your own build folder or a downloaded release.
  Picking one also sets `TOAST_SDK` for your terminals.
- **Scene editing.** One tab per `.tnode`, a Hierarchy with drag and drop and
  prefab instances, an Inspector generated from C++ reflection and Lua script
  variables, signal wiring. Undo is a branching history graph, with
  autosave.
- **Viewport.** Whatever the project's renderer draws, with a fly camera
  and an orbit camera, transform gizmos with snapping, a ruler. Extensions can add their
  own tools.
- **Play in place.** Play, simulate or play in a separate window. Play runs a
  clone, so what you change while playing never touches the scene.
- **Debug.** Breakpoints and stepping in C++ and Lua from your own code editor,
  through the SDK's [toast-dap](https://docs.nullptr.es/tools_toast_dap.html).
- **Assets.** An asset browser over every content folder and the read-only
  `core://` folders of the engine and extensions, with importing and
  thumbnails. Data assets get their own editor, and so do their schemas.
- **Extensions.** Add extensions by git URL or local folder; F7 rebuilds and
  hot reloads them without closing the editor.
- **Logs, git, shipping.** A Logs panel fed by the engine's log server; git
  commits, pushes and artwork locks; one-key builds of a shippable
  game (F8, Ctrl+F8).
- **Editor extensions.** C# assemblies that add panels, drawer tabs, asset
  editors or viewport tools, with native hot reload.

## Quick start

To use the editor, download it from the
[releases page](https://github.com/nullptr-studios/toast-editor/releases):
[Installing Toast Engine](https://docs.nullptr.es/start_install.html) has the
steps. What follows is for changing the editor itself.

Build the engine first, in a `toast-engine` checkout next to this one
(its README has the steps). Then, from here:

```powershell
xmake f -y -m releasedbg
xmake
xmake build editor_app
.\build\windows\x64\releasedbg\editor.exe
```

`xmake` builds the native editor extension against the SDK it finds:
`TOAST_SDK` if set, otherwise the first of `debug`, `releasedbg` and
`release` under `../toast-engine/build/windows/x64/`. `xmake build
editor_app` publishes the Avalonia app next to it. You need the .NET SDK 8 or
newer to build, and the .NET 8 desktop runtime to run it.

On first launch, open **Manage SDKs > Add custom SDK** and pick
`../toast-engine/build/windows/x64/releasedbg`, then **New project**. The
[getting started guide](https://docs.nullptr.es/getting_started.html) goes
from there to a finished game.

## Repository layout

| Path | What's there |
|---|---|
| `app/` | The Avalonia app: start window, SDK manager, workspace panels, asset browser, logs, git, editor extension host (`EditorExtension.props` is what extension projects import) |
| `src/` | The native editor extension: workspaces, play clones, inspector streaming, picking, gizmos, history |
| `include/editor/` | Headers that editor-aware engine extensions compile against: the viewport and workspace host interfaces, and the camera type |
| `protos/` | Protobuf messages between the app and the engine |
| `tools/release/` | Packaging: the installers and the list of release names |
| `editor.toast` | The editor extension's manifest. The app finds it by walking up from `editor.exe`, so run the editor from inside the checkout |

## Extending the editor

There are two ways in, and extensions often use both:

| You want to | Write | Docs |
|---|---|---|
| Add panels and tools to the editor | A C# project importing `app/EditorExtension.props`, with a class implementing `IEditorExtension` | [Editor extensions in C#](https://docs.nullptr.es/editor_manual_extensions.html) |
| Draw into the viewport, react to workspace events, or provide tools that edit the world | C++ in your engine extension, against `include/editor/` | [The editor SDK for C++](https://docs.nullptr.es/editor_extensions_cpp.html) |

## Documentation

**[docs.nullptr.es](https://docs.nullptr.es)** has the editor manual, panel by
panel, alongside the engine docs. **Help > Documentation** (F1) in the editor
opens it.

## Contributing

We use the same branch model as toast-engine: `feature/*` branches merge
into `dev`, and `dev` merges into `main`. Every push to `main` is released to everyone who has the
editor installed, named after the next animal in `tools/release/animals.txt`. Build both the extension and the app before opening a pull request, and keep
the editor free of dependencies on any particular extension: anything renderer
or gameplay specific belongs in that extension, reached through the interfaces
in `include/editor/`. Docs changes are linted with `xmake docs lint` from the
toast-engine checkout.

## License

MIT. See [LICENSE](LICENSE).
