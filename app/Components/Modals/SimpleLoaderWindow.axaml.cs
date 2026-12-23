/**
 * @file SimpleLoaderWindow.axaml.cs
 * @author Xein
 * @date 06 Jun 2026
 * @brief Plain progress window that runs a LoaderViewModel's task list and shows its console
 * @ingroup editor_components
 */

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Lucide.Avalonia;

namespace editor.Components.Modals;

/**
 * @brief Loader window without the splash art; SplashLoaderWindow is the startup variant
 *
 * Starts the tasks once the window has opened, keeps the console scrolled to the bottom, shows a red
 * MessageModal when a task fails, and closes itself when the view model says so.
 *
 * @code
 * var vm = new LoaderViewModel([LoaderTask.Run("Compile", "xmake", "build")]);
 * await new SimpleLoaderWindow(vm).ShowDialog(owner);
 * @endcode
 * @mainthread
 * @ingroup editor_components
 */
public partial class SimpleLoaderWindow : Window {
	public SimpleLoaderWindow() {
		InitializeComponent();
	}

	/**
	 * @brief Wires @p vm's close, error and console callbacks to this window
	 * @param vm  Tasks to run
	 */
	public SimpleLoaderWindow(LoaderViewModel vm) {
		InitializeComponent();
		DataContext = vm;

		vm.OnClose = () => Dispatcher.UIThread.Post(Close);
		vm.OnTaskError = async (title, msg) => await new MessageModal(new ModalConfig(
			title, msg,
			Icon: LucideIconKind.CircleX,
			IconColor: Application.Current!.TryGetResource("Red", null, out var r) ? r as SolidColorBrush : null
		)).ShowDialog(this);

		vm.ConsoleLines.CollectionChanged += (_, _) =>
			ConsoleScroll.ScrollToEnd();

		Opened += (_, _) => Dispatcher.UIThread.InvokeAsync(vm.StartAsync, DispatcherPriority.Background);
	}
}
