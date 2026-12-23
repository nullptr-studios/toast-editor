/**
 * @file CompactImportWindowViewModel.cs
 * @author Xein
 * @date 29 Jun 2026
 * @brief Logic of the small import dialog for files dropped from outside the project
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using editor.Components.Modals;

namespace editor.Assets.Importers;

/**
 * @brief Imports a handful of dropped files into one content folder
 *
 * By default each file is first copied into the project's artwork folder
 * ("Move to artwork"), so it can be reimported later. With that off, the
 * file is imported from where it is, with a made-up `artwork://<name>`
 * source, and reimport won't work for it.
 *
 * @ingroup editor_assets
 * @mainthread
 */
public partial class CompactImportWindowViewModel : ViewModelBase {
	private readonly IReadOnlyList<string> m_filePaths;
	private readonly List<IAssetImporter> m_importers;
	private readonly ImportTreeState m_state;
	[ObservableProperty] private string m_artworkDestination = "artwork://";

	[ObservableProperty] private string m_locationPath;
	[ObservableProperty] private bool m_moveToArtwork = true;

	private Window? m_window;

	/**
	 * @brief Prepares the dialog
	 * @param filePaths     Dropped files
	 * @param locationPath  Destination folder (virtual)
	 */
	public CompactImportWindowViewModel(IReadOnlyList<string> filePaths, string locationPath) {
		m_filePaths = filePaths;
		m_locationPath = locationPath;
		m_state = ImportTreeState.Load();

		m_importers = ImporterRegistry.CreateAll();

		RebuildSettingsCards();
	}

	public ObservableCollection<ImporterSettingsCardVM> SettingsCards { get; } = [];

	public string FileListSummary {
		get {
			if (m_filePaths.Count == 1) return Path.GetFileName(m_filePaths[0]);
			return $"{m_filePaths.Count} files";
		}
	}

	/**
	 * @brief Called when the dialog loads
	 * @param window  The dialog
	 */
	public void SetWindow(Window window) {
		m_window = window;
	}

	/**
	 * @brief Picks the destination content folder
	 * @return Completes when the picker closes
	 */
	[RelayCommand]
	private async Task BrowseLocation() {
		if (m_window is null) return;
		var result = await AssetTreePicker.PickFolder(m_window);
		if (result is not null) LocationPath = result;
	}

	/**
	 * @brief Picks the artwork folder
	 * @return Completes when the picker closes
	 */
	[RelayCommand]
	private async Task BrowseArtworkDestination() {
		if (m_window is null) return;
		var result = await AssetTreePicker.PickArtworkFolder(m_window, "Select Artwork Destination");
		if (result is not null) ArtworkDestination = result;
	}

	/**
	 * @brief Imports every file as a task in a progress window, rebuilds the asset database at the end and closes the dialog
	 * @return Completes when the progress window closes
	 */
	[RelayCommand]
	private async Task Import() {
		string? artworkDir = null;
		if (MoveToArtwork) {
			artworkDir = ProjectContext.Resolve(ArtworkDestination);
			Directory.CreateDirectory(artworkDir);
		}

		var tasks = m_filePaths.Select(filePath => LoaderTask.DoWithProgress(
			Path.GetFileName(filePath),
			async (log, progress) => await ImportFile(filePath, artworkDir, log, progress)
		)).ToList();

		var vm = new LoaderViewModel(tasks) {
			OnComplete = async () => {
				AssetDatabase.RebuildAssetDatabase();
				ProjectContext.RaiseAssetsChanged();
				await Task.CompletedTask;
			}
		};

		var loader = new SimpleLoaderWindow(vm);
		await loader.ShowDialog(m_window!);
		m_window!.Close();
	}

	/**
	 * @brief Imports one dropped file
	 * @param filePath    Dropped file
	 * @param artworkDir  Real artwork folder to copy into, or null
	 * @param log         Log sink
	 * @param progress    Progress sink
	 * @return Completes when done or skipped
	 */
	private async Task ImportFile(string filePath, string? artworkDir, Action<string> log, Action<double> progress) {
		// Copy into artwork first (overwriting a file of the same name) so the
		// source lives in the project.
		var realSourcePath = filePath;

		if (MoveToArtwork && artworkDir is not null) {
			var artworkDest = Path.Combine(artworkDir, Path.GetFileName(filePath));
			File.Copy(filePath, artworkDest, true);
			realSourcePath = artworkDest;
		}

		var ext = Path.GetExtension(realSourcePath).ToLowerInvariant();
		var importer = m_importers.FirstOrDefault(i => i.CanHandle(realSourcePath));
		if (importer is null) {
			log($"No importer for extension '{ext}', skipping.");
			return;
		}

		var destDir = ProjectContext.Resolve(LocationPath);
		Directory.CreateDirectory(destDir);

		// Tracked import: skip unchanged sources (by hash), otherwise run the
		// import or reimport and record the outputs for next time.
		if (MoveToArtwork) {
			var sourceVirtual = ProjectContext.ToVirtual(realSourcePath)
				?? throw new InvalidOperationException(
					$"File is outside project: {realSourcePath}");
			var hash = AssetDatabase.ComputeHash(realSourcePath);
			if (AssetDatabase.IsUpToDate(sourceVirtual, hash)) {
				log("Already up to date, skipping.");
				return;
			}

			var outputs = await ArtworkImport.RunAsync(importer, realSourcePath, sourceVirtual, destDir,
				AssetDatabase.GetArtworkOutputs(sourceVirtual), log, progress);
			if (outputs is null) return;
			AssetDatabase.UpdateArtworkDatabase(sourceVirtual, hash, outputs);
		} else {
			log("Note: source outside project — reimport unavailable.");
			var fakeVirtual = "artwork://" + Path.GetFileName(realSourcePath);
			var ctx = new ImportContext { DestDir = destDir, SourceVirtualPath = fakeVirtual };
			await importer.Import(realSourcePath, ctx, log, progress);
		}

		log("Done.");
	}

	[RelayCommand]
	private void Cancel() {
		m_window?.Close();
	}

	private void RebuildSettingsCards() {
		SettingsCards.Clear();
		var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var importer in m_importers) {
			if (!m_filePaths.Any(path => importer.CanHandle(path))) continue;

			foreach (var settingsImporter in importer.GetAllSettingsImporters())
				if (seenNames.Add(settingsImporter.DisplayName))
					SettingsCards.Add(new ImporterSettingsCardVM(settingsImporter, m_state));
		}
	}
}
