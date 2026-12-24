/**
 * @file Program.cs
 * @author Xein
 * @date 12 May 2026
 * @brief Process entry point: helper modes, environment setup and the Avalonia app builder.
 * @ingroup editor_app
 */

using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using editor.Engine;
using editor.Git;
using editor.Install;

namespace editor;

/**
 * @brief Entry point of `editor.exe`
 *
 * The same executable serves three purposes: git's askpass helper (when git
 * starts it to ask for credentials), `editor.exe --register` to install the
 * `.toast` file association and exit, and the editor itself. The engine is
 * not loaded here; that happens when a project opens (ToastEngine).
 *
 * @ingroup editor_app
 * @see @ref editor_start, @ref arch_editor
 */
internal sealed class Program {
	/**
	 * @brief Picks the mode and runs it
	 * @param args  Command line, a `.toast` path opens that project directly (App handles it)
	 * @return Process exit code
	 */
	[STAThread]
	public static int Main(string[] args) {
		// Unhandled exceptions go to stdout, which the log server captures when
		// it started us; otherwise they're lost with the console.
		AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.WriteLine($"[editor] UNHANDLED: {e.ExceptionObject}");
		TaskScheduler.UnobservedTaskException += (_, e) => Console.WriteLine($"[editor] UNOBSERVED: {e.Exception}");
		if (GitAskpass.IsHelperInvocation) return GitAskpass.RunHelper(args);

		if (args.Contains("--register")) {
			ShellIntegration.Apply();
			return 0;
		}

		// TOAST_PATH and TOAST_EDITOR_SDK go into this process right away, before any extension build can start;
		// the file association and the stored user variables are kept current in the background.
		ShellIntegration.SetProcessEnvironment();
		Task.Run(ShellIntegration.Apply);
		// mimalloc in slang-compiler.dll reads this when the engine loads; 0
		// makes it give freed memory back at once instead of holding it.
		if (Environment.GetEnvironmentVariable("MIMALLOC_PURGE_DELAY") is null) Environment.SetEnvironmentVariable("MIMALLOC_PURGE_DELAY", "0");

		var exitCode = BuildAvaloniaApp()
			.StartWithClassicDesktopLifetime(args);
		// quitting closes the main window last, so its engine may still be waiting for a dispatcher turn
		ToastEngine.DisposePending();
		return exitCode;
	}

	/**
	 * @brief Configures Avalonia: Inter font, dev tools in Debug, and the Win32 composition order
	 *
	 * Composition modes are tried in order: low-latency DXGI swap chain,
	 * WinUI, DirectComposition, then a redirection surface. When RenderDoc or
	 * Nsight is injected (GraphicsDebuggerDetector) the UI renders in
	 * software, so captures only contain the engine's frames.
	 *
	 * Also used by the Avalonia XAML previewer.
	 *
	 * @return The builder
	 */
	public static AppBuilder BuildAvaloniaApp() {
		var builder = AppBuilder.Configure<App>()
			.UsePlatformDetect()
#if DEBUG
			.WithDeveloperTools()
#endif
			.WithInterFont();

		// dxgi swap chain follows vblank of the fastest monitor
		var win32 = new Win32PlatformOptions {
			CompositionMode = [
				Win32CompositionMode.LowLatencyDxgiSwapChain,
				Win32CompositionMode.WinUIComposition,
				Win32CompositionMode.DirectComposition,
				Win32CompositionMode.RedirectionSurface
			]
		};

		// Force software rendering under RenderDoc or Nsight.
		if (GraphicsDebuggerDetector.IsAttached) {
			win32.RenderingMode = [ Win32RenderingMode.Software ];
			builder = builder.With(new X11PlatformOptions {
				RenderingMode = [ X11RenderingMode.Software ]
			});
		}

		builder = builder.With(win32);

		return System.Diagnostics.Debugger.IsAttached ? builder.LogToTrace() : builder;
	}
}
