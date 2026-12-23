/**
 * @file EngineAssets.cs
 * @author Xein
 * @date 12 Dec 2026
 * @brief Asks the engine to create, import and thumbnail assets whose types are defined in C++
 * @ingroup editor_engine
 */

using editor.Assets;
using System.Collections.Generic;
using System;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace editor.Engine;

/**
 * @brief Wrappers over `toast_asset_create`, `toast_asset_import` and `toast_asset_thumbnail`
 *
 * Asset types declared with reflection on the C++ side (ReflectedAsset) have
 * no C# code of their own; the browser goes through here instead. Every call
 * runs on the tick thread via ToastEngine.OnTickThread(), so it blocks the
 * caller until the engine finishes a tick.
 *
 * @ingroup editor_engine
 * @see @ref manual_assets
 */
public static partial class EngineAssets {
	/**
	 * @brief One file an engine import produced
	 * @param Path  Real path of the output
	 * @param Type  Asset type name of the output
	 * @param Uid   UID the importer assigned, or null when the editor should make one
	 * @return The output record
	 */
	public sealed record ImportedOutput(string Path, string Type, string? Uid);

	/**
	 * @brief Has the engine write a new, default asset of @p type at @p path
	 * @param type  Asset type name
	 * @param path  Real path
	 * @return False when the engine isn't up or refused
	 */
	public static bool Create(string type, string path) {
		if (!ToastEngine.IsEngineReady) return false;
		return ToastEngine.OnTickThread(() => toast_asset_create(type, path)) == 1;
	}

	/**
	 * @brief Runs the engine importer of @p type on @p source
	 *
	 * The engine answers with JSON: `{"ok": true, "outputs": [{"path", "type",
	 * "uid"}]}` or `{"ok": false, "error": "..."}`.
	 *
	 * @param type          Asset type whose importer runs
	 * @param source        Real path of the source file
	 * @param destDir       Folder the outputs go to
	 * @param settingsJson  Importer settings as a JSON object
	 * @return The outputs
	 * @throws EngineNotReadyException  Before the engine started
	 * @throws InvalidOperationException  When the importer failed, with its message
	 */
	public static IReadOnlyList<ImportedOutput> Import(string type, string source, string destDir, string settingsJson) {
		if (!ToastEngine.IsEngineReady) throw new EngineNotReadyException();
		var reply = ToastEngine.OnTickThread(() => Marshal.PtrToStringUTF8(toast_asset_import(type, source, destDir, settingsJson)) ?? "");
		var result = JsonNode.Parse(reply)!;
		if (result["ok"]?.GetValue<bool>() != true)
			throw new InvalidOperationException(result["error"]?.GetValue<string>() is { Length: > 0 } error ? error : $"the {type} import failed");

		var outputs = new List<ImportedOutput>();
		foreach (var output in result["outputs"]!.AsArray())
			outputs.Add(new ImportedOutput(
				output!["path"]!.GetValue<string>(),
				output["type"]!.GetValue<string>(),
				output["uid"]?.GetValue<string>() is { Length: > 0 } uid ? uid : null));
		return outputs;
	}

	/**
	 * @brief Renders a thumbnail through the type's engine-side thumbnailer
	 * @param type    Asset type name
	 * @param source  Real path of the asset
	 * @param uid     Asset UID
	 * @param size    Edge length in pixels; the image is square
	 * @return `size * size` RGBA8 pixels, or null when the type has no thumbnail
	 * @throws EngineNotReadyException  Before the engine started
	 */
	public static byte[]? Thumbnail(string type, string source, string uid, uint size) {
		if (!ToastEngine.IsEngineReady) throw new EngineNotReadyException();
		var pixels = new byte[size * size * 4];
		return ToastEngine.OnTickThread(() => toast_asset_thumbnail(type, source, uid, size, pixels, (uint)pixels.Length)) == 1 ? pixels : null;
	}

	/**
	 * @brief Engine export
	 * @param type          Type
	 * @param source        Source path
	 * @param destDir       Output folder
	 * @param settingsJson  Settings
	 * @return UTF-8 JSON reply owned by the engine
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial IntPtr toast_asset_import(string type, string source, string destDir, string settingsJson);

	/**
	 * @brief Engine export
	 * @param type  Type
	 * @param path  Real path
	 * @return 1 on success
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial int toast_asset_create(string type, string path);

	/**
	 * @brief Engine export
	 * @param type      Type
	 * @param source    Asset path
	 * @param uid       UID
	 * @param size      Edge length
	 * @param rgba      Output pixels
	 * @param capacity  Size of @p rgba
	 * @return 1 when written
	 */
	[LibraryImport("toast_engine", StringMarshalling = StringMarshalling.Utf8)]
	private static partial int toast_asset_thumbnail(string type, string source, string uid, uint size, byte[] rgba, uint capacity);
}
