/**
 * @file AssetBrowserView.axaml.cs
 * @author Xein
 * @date 05 Jun 2026
 * @brief Code-behind of the asset browser: pointer selection, marquee, drag and drop, context menus and shortcuts
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using editor.Assets.Importers;
using editor.Assets.Types;
using editor.Components.Elements;
using editor.Workspace;
using Lucide.Avalonia;

namespace editor.Assets;

/**
 * @brief The asset browser panel's view
 *
 * Most behavior lives in AssetBrowserViewModel; this class handles what
 * needs raw input:
 * - Click selects, Ctrl/Shift extend. Clicking an already selected tile
 *   with no modifier waits for release, so dragging a multi-selection
 *   doesn't collapse it.
 * - Dragging a tile 4px starts a drag carrying the selected paths (for
 *   moves inside the browser) and asset refs (for other editors' asset
 *   fields and the viewport).
 * - Dragging on empty space draws a selection marquee (Ctrl keeps the
 *   current selection).
 * - Folder tiles, the folder tree and the breadcrumbs accept moves and
 *   OS file drops; empty grid space accepts OS file drops into the
 *   current folder, which goes to the import flow.
 * - Shortcuts: Ctrl+A, F2, Delete, Ctrl+C/X/V, Ctrl+D (not while typing or
 *   in play mode).
 *
 * @ingroup editor_assets
 * @mainthread
 * @see editor_assets
 */
public partial class AssetBrowserView : UserControl {
	private const double DragThreshold = 4;
	private PointerPressedEventArgs? m_pressArgs;

	private object? m_pressItem;
	private bool m_deferSelect;
	private bool m_marquee;
	private Point m_marqueeStart;
	private IReadOnlyCollection<object>? m_marqueeKeep;
	private Point m_pressPoint;

	public AssetBrowserView() {
		InitializeComponent();

		AssetRepeater.AddHandler(PointerPressedEvent, OnCardPointerPressed, RoutingStrategies.Tunnel);
		AssetRepeater.AddHandler(PointerMovedEvent, OnCardPointerMoved, RoutingStrategies.Tunnel);
		AssetRepeater.AddHandler(PointerReleasedEvent, OnCardPointerReleased, RoutingStrategies.Tunnel);
		AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
		AssetScroll.PointerMoved += OnAssetAreaPointerMoved;
		AssetScroll.PointerReleased += OnAssetAreaPointerReleased;
		AssetScroll.PointerCaptureLost += (_, _) => EndMarquee();

		var bg = this.FindControl<Border>("AssetViewBackground");
		if (bg?.ContextMenu is { } menu) menu.Opening += (_, _) => RebuildContextMenu(menu);

		AssetBrowserViewModel? subscribed = null;
		DataContextChanged += (_, _) => {
			if (subscribed is not null) {
				subscribed.PropertyChanged -= OnViewModelPropertyChanged;
				subscribed.ItemRevealed -= OnItemRevealed;
			}

			subscribed = DataContext as AssetBrowserViewModel;
			if (subscribed is not null) {
				subscribed.PropertyChanged += OnViewModelPropertyChanged;
				subscribed.ItemRevealed += OnItemRevealed;
			}

			ApplyCardSize();
		};
	}

	private AssetBrowserViewModel Vm => (AssetBrowserViewModel)DataContext!;

	/**
	 * @brief Scrolls a tile into view after "reveal in browser"
	 * @param item  Folder or file
	 */
	private void OnItemRevealed(object item) {
		Avalonia.Threading.Dispatcher.UIThread.Post(() => {
			var index = Vm.CurrentItems.IndexOf(item);
			if (index < 0) return;
			AssetRepeater.GetOrCreateElement(index).BringIntoView();
		}, Avalonia.Threading.DispatcherPriority.Loaded);
	}

	/**
	 * @brief Picks the "folder" or "file" tile template
	 * @param sender  Selector
	 * @param e       Template request
	 */
	private void OnSelectTemplateKey(object? sender, SelectTemplateEventArgs e) {
		e.TemplateKey = e.DataContext is AssetFolder ? "folder" : "file";
	}

	/**
	 * @brief Press on a tile: right button selects it (unless already selected) and prepares its menu; left button selects and arms a drag
	 * @param sender  Repeater
	 * @param e       Press
	 */
	private void OnCardPointerPressed(object? sender, PointerPressedEventArgs e) {
		// Right button: select and fill the file menu's Tags submenu.
		var point = e.GetCurrentPoint(this);
		if (point.Properties.IsRightButtonPressed) {
			if (GetCardItem(e.Source) is { } rightClicked) {
				if (!Vm.SelectedItems.Contains(rightClicked)) Vm.SelectItem(rightClicked, KeyModifiers.None);
				if (rightClicked is AssetFile rightClickedFile) PrepareFileContextMenu(e.Source, rightClickedFile);
				e.Handled = true;
			}

			return;
		}

		// Left button: tag chip x buttons handle themselves. A plain click on a
		// selected tile defers selection to release so a drag keeps the group.
		if (!point.Properties.IsLeftButtonPressed) return;
		if (IsTagRemoveButton(e.Source)) return;
		var item = GetCardItem(e.Source);
		if (item is null) return;
		m_deferSelect = e.KeyModifiers == KeyModifiers.None && Vm.SelectedItems.Contains(item);
		if (!m_deferSelect) Vm.SelectItem(item, e.KeyModifiers);
		Focus();
		m_pressItem = item;
		m_pressArgs = e;
		m_pressPoint = e.GetPosition(this);

		e.Handled = true;
	}

	/**
	 * @brief Starts the drag once the pointer passes the threshold
	 *
	 * The data always has AssetDragData.ItemsFormat (paths, for moves inside
	 * the browser). A file with a UID also adds AssetDragData.Format (one
	 * AssetDragRef), plus AssetDragData.MultiFormat when it's part of a
	 * multi-selection. Folders only carry paths.
	 *
	 * @param sender  Repeater
	 * @param e       Move
	 */
	private async void OnCardPointerMoved(object? sender, PointerEventArgs e) {
		if (m_pressItem is null || m_pressArgs is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
		var delta = e.GetPosition(this) - m_pressPoint;
		if (delta.X * delta.X + delta.Y * delta.Y < DragThreshold * DragThreshold) return;

		var pressed = m_pressItem;
		var args = m_pressArgs;
		m_deferSelect = false;
		m_pressItem = null;
		m_pressArgs = null;

		var paths = Vm.DragPaths(pressed);
		if (paths.Count == 0) return;

		var data = new DataTransfer();
		data.Add(DataTransferItem.Create(AssetDragData.ItemsFormat, paths));

		// Other editors only understand asset refs.
		if (pressed is AssetFile { Uid: { } uid } file) {
			data.Add(DataTransferItem.Create(AssetDragData.Format,
				new AssetDragRef(uid, file.Definition?.Type ?? "", file.Name)));

			var selectedFiles = Vm.SelectedItems
				.OfType<AssetFile>()
				.Where(f => f.Uid is not null)
				.ToList();
			if (selectedFiles is { Count: > 1 } && selectedFiles.Any(f => f.Uid == uid)) {
				var refs = selectedFiles
					.Select(f => new AssetDragRef(f.Uid!, f.Definition?.Type ?? "", f.Name))
					.ToList();
				data.Add(DataTransferItem.Create(AssetDragData.MultiFormat, refs));
			}
		}

		await DragDrop.DoDragDropAsync(args, data, DragDropEffects.Copy | DragDropEffects.Move);
	}

	/**
	 * @brief Applies a deferred selection and disarms the drag
	 * @param sender  Repeater
	 * @param e       Release
	 */
	private void OnCardPointerReleased(object? sender, PointerReleasedEventArgs e) {
		if (m_deferSelect && m_pressItem is { } clicked) Vm.SelectItem(clicked, KeyModifiers.None);
		m_deferSelect = false;
		m_pressItem = null;
		m_pressArgs = null;
	}

	/**
	 * @brief Double click: a folder opens (clearing search), a file opens in its editor if it has one
	 * @param sender  Tile
	 * @param e       Tap
	 */
	private void OnCardDoubleTapped(object? sender, TappedEventArgs e) {
		var item = GetCardItem(e.Source);
		switch (item) {
			case AssetFolder folder:
				Vm.SearchText = "";
				Vm.SelectedFolder = folder;
				e.Handled = true;
				break;
			case AssetFile file when Vm.CanOpenForEditing(file):
				EditorManager.RequestOpen(file);
				e.Handled = true;
				break;
		}
	}

	/**
	 * @brief Drag over a tile (only folder tiles accept)
	 * @param sender  Tile
	 * @param e       Drag
	 */
	private void OnCardDragOver(object? sender, DragEventArgs e) {
		OnFolderDragOver(GetCardItem(e.Source) as AssetFolder, e);
	}

	/**
	 * @brief Drop on a tile
	 * @param sender  Tile
	 * @param e       Drop
	 */
	private void OnCardDrop(object? sender, DragEventArgs e) {
		OnFolderDrop(GetCardItem(e.Source) as AssetFolder, e);
	}

	/**
	 * @brief Drag over the folder tree or breadcrumbs, which take drops like folder tiles
	 * @param sender  Tree or breadcrumb bar
	 * @param e       Drag
	 */
	private void OnFolderTargetDragOver(object? sender, DragEventArgs e) {
		OnFolderDragOver(GetDropFolder(e.Source, sender), e);
	}

	/**
	 * @brief Drop on the folder tree or breadcrumbs
	 * @param sender  Tree or breadcrumb bar
	 * @param e       Drop
	 */
	private void OnFolderTargetDrop(object? sender, DragEventArgs e) {
		OnFolderDrop(GetDropFolder(e.Source, sender), e);
	}

	/**
	 * @brief Walks up from the hit control to the folder (or breadcrumb) it shows
	 * @param source  Hit control
	 * @param root    Where to stop
	 * @return Folder, or null
	 */
	private static AssetFolder? GetDropFolder(object? source, object? root) {
		for (var ctrl = source as Control; ctrl is not null && !ReferenceEquals(ctrl, root); ctrl = ctrl.Parent as Control) {
			switch (ctrl.DataContext) {
				case AssetFolder folder: return folder;
				case BreadcrumbItem { Folder: { } folder }: return folder;
			}
		}

		return null;
	}

	/**
	 * @brief Move for browser items the folder can take, Copy for OS files into a writable folder, else None
	 * @param target  Folder, or null
	 * @param e       Drag
	 */
	private void OnFolderDragOver(AssetFolder? target, DragEventArgs e) {
		e.Handled = true;
		e.DragEffects = DragDropEffects.None;
		if (target is null) return;

		if (e.DataTransfer.TryGetValue(AssetDragData.ItemsFormat) is { } paths) {
			if (Vm.CanMoveItems(paths, target)) e.DragEffects = DragDropEffects.Move;
		} else if (e.DataTransfer.Contains(DataFormat.File) && Vm.CanWriteToFolder(target)) {
			e.DragEffects = DragDropEffects.Copy;
		}
	}

	/**
	 * @brief Moves browser items into the folder, or hands OS files to the import flow with the folder as destination
	 * @param target  Folder, or null
	 * @param e       Drop
	 */
	private async void OnFolderDrop(AssetFolder? target, DragEventArgs e) {
		if (target is null) return;

		if (e.DataTransfer.TryGetValue(AssetDragData.ItemsFormat) is { } paths) {
			if (!Vm.CanMoveItems(paths, target)) return;
			Vm.MoveItems(paths, target);
			e.Handled = true;
			return;
		}

		if (!e.DataTransfer.Contains(DataFormat.File) || !Vm.CanWriteToFolder(target)) return;
		var local = e.DataTransfer.TryGetFiles()?.Select(i => i.TryGetLocalPath()).OfType<string>().ToList();
		if (local is not { Count: > 0 }) return;
		e.Handled = true;
		await Vm.HandleDroppedFilesAsync(local, target);
	}

	/**
	 * @brief Whether the press hit a tag chip's remove button
	 * @param source  Hit control
	 * @return True for the button
	 */
	private static bool IsTagRemoveButton(object? source) {
		for (var ctrl = source as Control; ctrl is not null and not ItemsRepeater; ctrl = ctrl.Parent as Control)
			if (ctrl.Classes.Contains(TagStrip.RemoveClass))
				return true;
		return false;
	}

	/**
	 * @brief Fills the Tags submenu as the file menu opens, or disables it when there's no file
	 * @param sender  Menu
	 * @param e       Open event
	 */
	private void OnFileContextMenuOpening(object? sender, CancelEventArgs e) {
		if (sender is not ContextMenu menu) return;
		if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "TagsMenuItem") is not { } tagsItem) return;
		var file = menu.PlacementTarget?.DataContext as AssetFile ?? menu.DataContext as AssetFile;
		if (file is null) {
			tagsItem.Items.Clear();
			tagsItem.IsEnabled = false;
			ToolTip.SetTip(tagsItem, "Tags are unavailable for this item");
			return;
		}

		menu.DataContext = file;
		RebuildTagsMenu(tagsItem, file);
	}

	/**
	 * @brief Keyboard or touch context request on a file tile
	 * @param sender  Tile border
	 * @param e       Request
	 */
	private void OnFileContextRequested(object? sender, ContextRequestedEventArgs e) {
		if (sender is Border { DataContext: AssetFile file } card)
			PrepareFileContextMenu(card, file);
	}

	/**
	 * @brief Finds the tile's context menu, points it at the file and rebuilds its Tags submenu
	 * @param source  Control inside the tile
	 * @param file    File
	 */
	private void PrepareFileContextMenu(object? source, AssetFile file) {
		for (var control = source as Control; control is not null and not ItemsRepeater;
		     control = control.Parent as Control) {
			if (control.ContextMenu is not { } menu) continue;
			menu.DataContext = file;
			if (menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.Name == "TagsMenuItem") is { } tagsItem)
				RebuildTagsMenu(tagsItem, file);
			return;
		}
	}

	/**
	 * @brief Builds one checkbox item per project tag, checked means every target has the tag; clicking adds it to all or removes it from all
	 *
	 * Targets are the selected taggable files when @p file is selected,
	 * else just @p file. With no tags or nothing taggable the item is
	 * disabled with a tooltip saying why.
	 *
	 * @param tagsItem  The "Tags" menu item
	 * @param file      Right-clicked file
	 */
	private void RebuildTagsMenu(MenuItem tagsItem, AssetFile file) {
		tagsItem.Items.Clear();

		var tags = AssetBrowserSettings.Tags;
		var targets = Vm.TagTargets(file);
		if (tags.Count == 0 || targets.Count == 0) {
			tagsItem.IsEnabled = false;
			ToolTip.SetTip(tagsItem, tags.Count == 0
				? "No tags yet. Create them in Project Settings > Editor > Asset Browser"
				: "Only assets in the project databases can be tagged");
			return;
		}

		tagsItem.IsEnabled = true;
		ToolTip.SetTip(tagsItem, targets.Count > 1 ? $"Applies to the {targets.Count} selected assets" : null);

		foreach (var tag in tags) {
			var dot = new Border {
				Width = 8,
				Height = 8,
				CornerRadius = new CornerRadius(100),
				Background = tag.Brush,
				VerticalAlignment = VerticalAlignment.Center
			};
			var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
			header.Children.Add(dot);
			header.Children.Add(new TextBlock { Text = tag.Name, VerticalAlignment = VerticalAlignment.Center });

			var item = new MenuItem {
				Header = header,
				ToggleType = MenuItemToggleType.CheckBox,
				StaysOpenOnClick = true,
				IsChecked = targets.All(t => t.TagIds.Contains(tag.Id))
			};
			item.Click += (_, _) => {
			    var current = Vm.TagTargets(file);
				var enable = !current.All(t => t.TagIds.Contains(tag.Id));
				Vm.SetTag(current, tag, enable);
				item.IsChecked = enable;
			};
			tagsItem.Items.Add(item);
		}
	}

	/**
	 * @brief Reapplies the tile size when it changes
	 * @param sender  View model
	 * @param e       Change
	 */
	private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) {
		if (e.PropertyName is nameof(AssetBrowserViewModel.CardWidth) or nameof(AssetBrowserViewModel.CardHeight))
			ApplyCardSize();
	}

	private void ApplyCardSize() {
		if (DataContext is not AssetBrowserViewModel vm || AssetRepeater.Layout is not UniformGridLayout layout) return;
		layout.MinItemWidth = vm.CardWidth;
		layout.MinItemHeight = vm.CardHeight;
	}

	/**
	 * @brief Walks up from the hit control to the tile's folder or file
	 * @param source  Hit control
	 * @return Item, or null
	 */
	private static object? GetCardItem(object? source) {
		var ctrl = source as Control;
		while (ctrl is not null and not ItemsRepeater) {
			if (ctrl.DataContext is AssetFolder or AssetFile)
				return ctrl.DataContext;
			ctrl = ctrl.Parent as Control;
		}

		return null;
	}

	/**
	 * @brief Press on empty grid space: clears the selection (unless Ctrl) and starts a marquee, except on the scroll
	 * bar
	 * @param sender  Grid area
	 * @param e       Press
	 */
	private void OnAssetAreaPointerPressed(object? sender, PointerPressedEventArgs e) {
		if (e.Handled) return;

		var additive = e.KeyModifiers.HasFlag(KeyModifiers.Control);
		if (!additive) Vm.ClearSelection();
		Focus();

		var onScrollBar = (e.Source as Visual)?.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>() is not null;
		if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || onScrollBar) return;

		m_marquee = true;
		m_marqueeStart = e.GetPosition(AssetRepeater);
		m_marqueeKeep = additive ? Vm.SelectedItems.ToList() : null;
		e.Pointer.Capture(AssetScroll);
	}

	/**
	 * @brief Updates the marquee rectangle and selects every realized tile it touches
	 * @param sender  Scroll viewer
	 * @param e       Move
	 */
	private void OnAssetAreaPointerMoved(object? sender, PointerEventArgs e) {
		if (!m_marquee) return;

		var now = e.GetPosition(AssetRepeater);
		var rect = new Rect(
			new Point(Math.Min(now.X, m_marqueeStart.X), Math.Min(now.Y, m_marqueeStart.Y)),
			new Point(Math.Max(now.X, m_marqueeStart.X), Math.Max(now.Y, m_marqueeStart.Y)));

		// Small movements are still a click on the background.
		if (!MarqueeRect.IsVisible && rect.Width < DragThreshold && rect.Height < DragThreshold) return;

		var inScroll = AssetRepeater.TranslatePoint(rect.TopLeft, AssetScroll) ?? rect.TopLeft;
		MarqueeRect.Margin = new Thickness(inScroll.X, inScroll.Y, 0, 0);
		MarqueeRect.Width = rect.Width;
		MarqueeRect.Height = rect.Height;
		MarqueeRect.IsVisible = true;

		var hit = new List<object>();
		foreach (var child in AssetRepeater.Children)
			if (child.DataContext is AssetFile or AssetFolder && child.Bounds.Intersects(rect))
				hit.Add(child.DataContext);
		Vm.SetSelection(hit, m_marqueeKeep);
	}

	/**
	 * @brief Ends the marquee and releases capture
	 * @param sender  Scroll viewer
	 * @param e       Release
	 */
	private void OnAssetAreaPointerReleased(object? sender, PointerReleasedEventArgs e) {
		EndMarquee();
		if (e.Pointer.Captured == AssetScroll) e.Pointer.Capture(null);
	}

	private void EndMarquee() {
		m_marquee = false;
		m_marqueeKeep = null;
		MarqueeRect.IsVisible = false;
	}

	/**
	 * @brief The toolbar "New" button opens the background menu under itself
	 * @param sender  Button
	 * @param e       Click
	 */
	private void OnNewButtonClick(object? sender, RoutedEventArgs e) {
		var bg = this.FindControl<Border>("AssetViewBackground");
		if (bg?.ContextMenu is not { } menu) return;
		menu.DataContext = DataContext;
		menu.PlacementTarget = sender as Control ?? bg;
		RebuildContextMenu(menu);
		menu.Open();
	}

	/**
	 * @brief Opens the full import window targeting the current folder
	 * @param sender  Button
	 * @param e       Click
	 */
	private async void Import_OnClick(object? sender, RoutedEventArgs e) {
		if (!Vm.CanWriteToSelectedFolder) return;
		var owner = TopLevel.GetTopLevel(this) as Window;
		if (owner is null) return;
		var destination = Vm.SelectedFolder is { } folder ? ProjectContext.ToVirtual(folder.Filepath) : null;
		var importWindow = new ImportWindow(destination);
		await importWindow.ShowDialog(owner);
	}

	/**
	 * @brief Empty grid space takes OS files into a writable current folder; asset refs are refused here
	 * @param sender  Grid area
	 * @param e       Drag
	 */
	private void OnAssetAreaDragOver(object? sender, DragEventArgs e) {
		if (e.DataTransfer.TryGetValue(AssetDragData.Format) is not null ||
		    e.DataTransfer.TryGetValue(AssetDragData.MultiFormat) is not null) {
			e.DragEffects = DragDropEffects.None;
			return;
		}

		e.DragEffects = Vm.CanWriteToSelectedFolder && e.DataTransfer.Contains(DataFormat.File)
			? DragDropEffects.Copy
			: DragDropEffects.None;
		e.Handled = true;
	}

	/**
	 * @brief Hands dropped OS files to the import flow for the current folder
	 * @param sender  Grid area
	 * @param e       Drop
	 */
	private async void OnAssetAreaDrop(object? sender, DragEventArgs e) {
		if (!Vm.CanWriteToSelectedFolder || !e.DataTransfer.Contains(DataFormat.File)) return;

		var storageItems = e.DataTransfer.TryGetFiles()?.ToList();
		if (storageItems is not { Count: > 0 }) return;

		var paths = new List<string>();
		foreach (var item in storageItems) {
			var local = item.TryGetLocalPath();
			if (local is not null) paths.Add(local);
		}

		if (paths.Count > 0)
			await Vm.HandleDroppedFilesAsync(paths);

		e.Handled = true;
	}

	/**
	 * @brief Browser shortcuts, skipped in text boxes and while play mode blocks shortcuts
	 * @param sender  View
	 * @param e       Key
	 */
	private void OnShortcut(object? sender, KeyEventArgs e) {
		if (e.Source is TextBox || PlayModeShortcuts.Blocked) return;

		if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control) {
			Vm.SelectAll();
			e.Handled = true;
			return;
		}

		var command = (e.Key, e.KeyModifiers) switch {
			(Key.F2, KeyModifiers.None) => Vm.RenameCommand,
			(Key.Delete, KeyModifiers.None) => Vm.DeleteCommand,
			(Key.C, KeyModifiers.Control) => Vm.CopyCommand,
			(Key.X, KeyModifiers.Control) => Vm.CutCommand,
			(Key.V, KeyModifiers.Control) => Vm.PasteCommand,
			(Key.D, KeyModifiers.Control) => Vm.DuplicateCommand,
			_ => null
		};

		if (command is null || !command.CanExecute(null)) return;
		command.Execute(null);
		e.Handled = true;
	}

	/**
	 * @brief Rebuilds the background ("New") menu each time it opens
	 *
	 * Keeps the first two items from the XAML, then adds: Node, Node 3D,
	 * Other nodes...; Material, Script, Data; one submenu per creatable
	 * asset category (including extension types); Refresh.
	 *
	 * @param menu  Background context menu
	 */
	private void RebuildContextMenu(ContextMenu menu) {
		// Drop everything after the two static items.
		while (menu.Items.Count > 2)
			menu.Items.RemoveAt(2);

		var vm = Vm;

		menu.Items.Add(new Separator());
		menu.Items.Add(MakeCommandItem("Node", vm.NewNodeCommand, "TextMuted", LucideIconKind.Circle));
		menu.Items.Add(MakeCommandItem("Node 3D", vm.NewNode3DCommand, "Red", LucideIconKind.Circle));
		menu.Items.Add(new MenuItem { Header = "Other nodes...", Command = vm.NewNodeGenericCommand });

		// Common asset types, with fallback colors when a type isn't registered.
		menu.Items.Add(new Separator());
		var materialDefinition = AssetTypeRegistry.ByExtension(".tmat");
		var luaDefinition = AssetTypeRegistry.ByExtension(".lua");
		var tomlDefinition = AssetTypeRegistry.ByExtension(".toml");
		menu.Items.Add(MakeCommandParameterItem(
			"Material",
			vm.NewAssetCommand,
			materialDefinition,
			materialDefinition?.ChipColor ?? "Green",
			materialDefinition?.Icon ?? LucideIconKind.Eclipse
		));
		menu.Items.Add(MakeCommandParameterItem(
			"Script",
			vm.NewAssetCommand,
			luaDefinition,
			luaDefinition?.ChipColor ?? "Magenta",
			luaDefinition?.Icon ?? LucideIconKind.CodeXml
		));
		menu.Items.Add(MakeCommandParameterItem(
			"Data",
			vm.NewAssetCommand,
			tomlDefinition,
			tomlDefinition?.ChipColor ?? "Cyan",
			tomlDefinition?.Icon ?? LucideIconKind.Database
		));
		// Every creatable type, grouped by category, sorted by name.
		foreach (var (category, types) in AssetTypeRegistry.CreatableByCategory
			         .OrderBy(entry => entry.Category, StringComparer.OrdinalIgnoreCase)) {
			var sub = new MenuItem { Header = category, IsEnabled = vm.CanWriteToSelectedFolder };
			foreach (var def in types.OrderBy(def => def.DisplayName, StringComparer.OrdinalIgnoreCase))
				sub.Items.Add(new MenuItem
					{ Header = def.DisplayName, Command = vm.NewAssetCommand, CommandParameter = def });
			menu.Items.Add(sub);
		}

		menu.Items.Add(new Separator());
		menu.Items.Add(new MenuItem { Header = "Refresh", Command = vm.RefreshCommand });
	}

	/**
	 * @brief Dark-theme brush resource
	 * @param key  Resource key
	 * @return Brush, or null
	 */
	private IBrush? GetBrush(string key) {
		if (Application.Current?.Resources.TryGetResource(key, ThemeVariant.Dark, out var r) == true)
			return r as IBrush;
		return null;
	}

	/**
	 * @brief Menu item with a 38px icon chip
	 * @param label     Text
	 * @param command   Command
	 * @param colorKey  Icon color resource
	 * @param icon      Icon
	 * @return The item
	 */
	private MenuItem MakeCommandItem(string label, ICommand command, string colorKey, LucideIconKind icon) {
		var chip = new Border {
			Width = 38, Height = 38,
			CornerRadius = new CornerRadius(4),
			Background = CheckerBrush.Instance,
			ClipToBounds = true,
			BorderBrush = GetBrush("Bg2"),
			BorderThickness = new Thickness(2)
		};
		chip.Child = new LucideIcon {
			Kind = icon,
			StrokeWidth = 2.5,
			Size = 20,
			Foreground = GetBrush(colorKey)
		};
		var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		panel.Children.Add(chip);
		panel.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
		return new MenuItem { Header = panel, Command = command };
	}

	/**
	 * @brief MakeCommandItem() with a command parameter (a copy of it, not shared code)
	 * @param label      Text
	 * @param command    Command
	 * @param parameter  Command parameter (an asset definition)
	 * @param colorKey   Icon color resource
	 * @param icon       Icon
	 * @return The item
	 */
	private MenuItem MakeCommandParameterItem(
		string label, ICommand command, object? parameter, string colorKey, LucideIconKind icon) {
		var chip = new Border {
			Width = 38, Height = 38,
			CornerRadius = new CornerRadius(4),
			Background = CheckerBrush.Instance,
			ClipToBounds = true,
			BorderBrush = GetBrush("Bg2"),
			BorderThickness = new Thickness(2)
		};
		chip.Child = new LucideIcon {
			Kind = icon,
			StrokeWidth = 2.5,
			Size = 20,
			Foreground = GetBrush(colorKey)
		};
		var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
		panel.Children.Add(chip);
		panel.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
		return new MenuItem { Header = panel, Command = command, CommandParameter = parameter };
	}

	/**
	 * @brief Theme brush or gray (unused)
	 * @param key  Resource key
	 * @return Brush
	 */
	private static IBrush ResolveColor(string key) {
		if (Application.Current?.TryGetResource(key, ThemeVariant.Default, out var res) == true && res is IBrush b)
			return b;
		return Brushes.Gray;
	}
}
