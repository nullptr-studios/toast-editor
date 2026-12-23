/**
 * @file BaseAsset.cs
 * @author Xein
 * @date 27 Jun 2026
 * @brief Base class of every asset type definition the asset browser knows
 * @ingroup editor_assets
 */

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using editor.Engine;
using Lucide.Avalonia;
using Tomlyn.Model;

namespace editor.Assets.Types;

/**
 * @brief Describes one asset type: file extension, look in the browser, and how it's created and edited
 *
 * One instance per type, shared by every file of that type; it's a
 * definition, not a file. Built-in subclasses in this folder are found by
 * reflection; extensions register theirs with IEditorHost.AddAssetType().
 * Types the engine reflects (C++ asset loaders) are wrapped in
 * ReflectedAsset and merged with a definition of the same #Type.
 *
 * @code
 * public sealed class HapticAsset : BaseAsset {
 *     public override string Type => "haptic";
 *     public override string Extension => ".thaptic";
 *     public override string DisplayName => "Haptic";
 *     public override string ChipText => "HAP";
 *     public override string ChipColor => "Magenta";
 *     public override LucideIconKind Icon => LucideIconKind.Vibrate;
 *     public override bool CanBeCreated => true;
 *     public override string Category => "Input";
 *     public override bool HasThumbnail => false;
 *     public override bool CanBeEdited => true;
 *     public override string EditorTool => "HapticsEditor";
 *     public override string SchemaPath => "";
 *     public override Task CreateAsync(string path) {
 *         File.WriteAllText(path, "duration = 0.2\n");
 *         return Task.CompletedTask;
 *     }
 * }
 * @endcode
 *
 * @ingroup editor_assets
 * @see AssetTypeRegistry, @ref editor_assets
 */
public abstract class BaseAsset {
	public abstract string Type { get; }
	public abstract string Extension { get; }
	public virtual IReadOnlyList<string> ExtraExtensions => [];
	public IEnumerable<string> AllExtensions => ExtraExtensions.Prepend(Extension);
	public abstract string DisplayName { get; }
	public abstract string ChipText { get; }
	public abstract string ChipColor { get; }
	public abstract LucideIconKind Icon { get; }
	public abstract bool CanBeCreated { get; }
	public abstract string Category { get; }
	public abstract bool HasThumbnail { get; }
	public abstract bool CanBeEdited { get; }
	/**
	 * Editor that opens it: "GenericEditor", "SchemaEditor", "NodeEditor", or
	 * a name an extension claims with IEditorHost.AddEditorOpener() or
	 * ToastTool.AssetTypes / ToastTool.Id.
	 */
	public abstract string EditorTool { get; }
	public abstract string SchemaPath { get; }

	public string Uid { get; set; } = "";
	public TomlTable? Meta { get; set; }

	public virtual IReadOnlyList<string> CppTypeNames {
		get {
			var parts = Type.Split('_');
			return [string.Concat(parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]))];
		}
	}

	/**
	 * @brief Renders the thumbnail; the default asks the engine to render it
	 * @param realPath  File on disk
	 * @param uid       Asset UID; names the cached thumbnail
	 */
	public virtual void GenerateThumbnail(string realPath, string uid) {
		if (HasThumbnail) ThumbnailService.GenerateFromEngine(Type, realPath, uid);
	}

	/**
	 * @brief Writes a new asset file for the New menu
	 *
	 * The default asks the engine to write a default file and writes an
	 * empty file when the engine can't. The browser writes the `.meta`
	 * afterwards.
	 *
	 * @param path  Real path of the file to create
	 * @return Completes when the file exists
	 */
	public virtual Task CreateAsync(string path) {
		if (!EngineAssets.Create(Type, path)) File.WriteAllText(path, "");
		return Task.CompletedTask;
	}
}
