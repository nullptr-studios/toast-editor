/**
 * @file PlayModeShortcuts.cs
 * @author dario
 * @date 25 Sep 2026
 * @brief Blocks editor shortcuts while the running game has the keyboard
 * @ingroup editor_workspace
 */

using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using editor.Engine;

namespace editor.Workspace;

/**
 * @brief App-wide guard that stops editor shortcuts from firing while the game owns input
 *
 * The game owns the keyboard while a workspace plays and its viewport holds game input, and also while
 * the engine console is open. During that time every KeyBinding in the app is inert and Alt doesn't open
 * the menu bar, so pressing F5 or Alt in a game does what the game wants. App startup calls Install() once.
 * @mainthread
 * @ingroup editor_workspace
 */
public static class PlayModeShortcuts {
	public static bool Blocked => ToastEngine.ConsoleOpen || (WorkspaceViewModel.AnyPlayActive && ViewportControl.AnyGameInput);

	/**
	 * @brief Wraps every KeyBinding's command in a GuardedCommand and swallows Alt while blocked
	 *
	 * KeyBindings fire before any routed handler and only check CanExecute, so their commands get wrapped
	 * app wide instead of disabled, which would also gray out the menus. Window access keys open the main
	 * menu on a lone Alt release and run Alt+letter; class handlers go first, so they never see them.
	 * ViewportControl forwards Alt to the game itself.
	 */
	public static void Install() {
		KeyBinding.CommandProperty.Changed.AddClassHandler<KeyBinding>((binding, e) => {
			if (e.NewValue is ICommand command and not GuardedCommand)
				binding.SetCurrentValue(KeyBinding.CommandProperty, new GuardedCommand(command));
		});

		// the window access key handler opens the main menu on a lone Alt release and runs Alt+letter
		// class handlers go first so it never sees them and ViewportControl forwards Alt itself
		InputElement.KeyDownEvent.AddClassHandler<Window>(SwallowAlt, RoutingStrategies.Tunnel);
		InputElement.KeyUpEvent.AddClassHandler<Window>(SwallowAlt, RoutingStrategies.Tunnel);
		InputElement.KeyDownEvent.AddClassHandler<Window>(SwallowAccessKey, RoutingStrategies.Bubble);
	}

	/**
	 * @brief Returns true for either Alt key
	 * @param key Key to test
	 * @return True for LeftAlt or RightAlt
	 */
	public static bool IsAlt(Key key) => key is Key.LeftAlt or Key.RightAlt;

	/**
	 * @brief Tunnel handler that eats Alt presses and releases while blocked
	 * @param window Window receiving the key
	 * @param e      Key event
	 */
	private static void SwallowAlt(Window window, KeyEventArgs e) {
		if (Blocked && IsAlt(e.Key)) e.Handled = true;
	}

	/**
	 * @brief Bubble handler that eats Alt+key access-key combos while blocked
	 * @param window Window receiving the key
	 * @param e      Key event
	 */
	private static void SwallowAccessKey(Window window, KeyEventArgs e) {
		if (Blocked && e.KeyModifiers.HasFlag(KeyModifiers.Alt)) e.Handled = true;
	}

	/**
	 * @brief Command wrapper that refuses to run while Blocked, without disabling the original command
	 * @param inner The KeyBinding's real command
	 */
	private sealed class GuardedCommand(ICommand inner) : ICommand {
		public event EventHandler? CanExecuteChanged {
			add => inner.CanExecuteChanged += value;
			remove => inner.CanExecuteChanged -= value;
		}

		/**
		 * @brief False while Blocked, otherwise whatever the inner command says
		 * @param parameter Command parameter
		 * @return Whether it may run
		 */
		public bool CanExecute(object? parameter) => !Blocked && inner.CanExecute(parameter);

		/**
		 * @brief Runs the inner command if CanExecute() allows it
		 * @param parameter Command parameter
		 */
		public void Execute(object? parameter) {
			if (CanExecute(parameter)) inner.Execute(parameter);
		}
	}
}
