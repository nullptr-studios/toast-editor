/**
 * @file IAssetImporter.cs
 * @author Xein
 * @date 09 Jun 2026
 * @brief Interface of the artwork importers that turn source files (`.png`, `.fbx` ...) into assets
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using editor.Assets.Types;
using Lucide.Avalonia;

namespace editor.Assets.Importers;

/**
 * @brief Where an import writes and what it imports from
 * @ingroup editor_assets
 */
public record ImportContext {
	public required string DestDir { get; init; }

	/**
	 * @brief True when @p dir is already called @p name, so an importer doesn't nest `rock/rock/`
	 * @param dir   Folder
	 * @param name  Subfolder name the importer would create
	 * @return Case-insensitive name match
	 */
	public static bool AlreadyNamed(string dir, string name) {
		return string.Equals(
			new DirectoryInfo(dir).Name, name, StringComparison.OrdinalIgnoreCase);
	}
	public required string SourceVirtualPath { get; init; }

	public bool IsStaging { get; init; }
}

/**
 * @brief Turns one source file into one or more assets
 *
 * Today the only implementation is EngineImporter, which forwards to the
 * engine's importers; there's no extension hook for adding importers from C#.
 * An importer must write every output with MetaFile.Write(), because the
 * import pipeline learns what was produced by capturing those writes.
 *
 * @ingroup editor_assets
 */
public interface IAssetImporter {
	IReadOnlyList<string> SupportedExtensions { get; }

	string DisplayName { get; }

	LucideIconKind Icon { get; }

	BaseAsset PrimaryOutputType { get; }

	IReadOnlyList<BaseAsset> OutputTypes => [PrimaryOutputType];

	/**
	 * @brief Whether this importer takes a file
	 * @param filePath  Source file
	 * @return True when it does
	 */
	bool CanHandle(string filePath);

	/**
	 * @brief Importers whose settings show for this one (a model importer also shows its texture importer's)
	 * @return Importers, this one first
	 */
	IReadOnlyList<IAssetImporter> GetAllSettingsImporters() {
		return [this];
	}

	/**
	 * @brief Settings shown in the import window
	 * @return Settings with their current values
	 */
	IReadOnlyList<ImporterSetting> GetSettings();

	/**
	 * @brief Imports one file, runs off the UI thread
	 * @param realSourcePath  Source file on disk
	 * @param ctx             Destination and source path
	 * @param log             Receives progress lines for the import log
	 * @param progress        Receives 0 to 1, or null
	 * @return UIDs of the produced assets (EngineImporter returns UIDs; callers rely on MetaFile.Capture() for paths)
	 */
	Task<IReadOnlyList<string>> Import(
		string realSourcePath, ImportContext ctx, Action<string> log,
		Action<double>? progress = null);
}
