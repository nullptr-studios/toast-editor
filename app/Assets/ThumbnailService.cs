/**
 * @file ThumbnailService.cs
 * @author Xein
 * @date 06 Jun 2026
 * @brief Engine-rendered asset thumbnails, cached as PNGs.
 * @ingroup editor_assets
 */

using System;
using System.IO;
using editor.Engine;
using ImageMagick;

namespace editor.Assets;

/**
 * @brief Thrown when a thumbnail is asked for before the engine runs
 * @ingroup editor_assets
 */
public sealed class EngineNotReadyException : Exception {
	public EngineNotReadyException() : base("the engine is not running yet") { }
}

/**
 * @brief Renders asset thumbnails through the engine and stores them as `.toast/cache/thumbnails/<uid>.png`
 * @ingroup editor_assets
 * @see NodeThumbnails
 */
public static class ThumbnailService {
	private const uint Size = 110;
	public static event Action<string>? Updated;

	/**
	 * @brief Asks the engine to render a 110 by 110 RGBA thumbnail and writes it as PNG
	 * @param type      Asset type name
	 * @param realPath  Asset file
	 * @param uid       Asset UID; names the PNG
	 * @return Path of the PNG
	 * @throws InvalidOperationException  When the engine couldn't render it
	 */
	public static string GenerateFromEngine(string type, string realPath, string uid) {
		var destDir = Path.Combine(ProjectContext.CachePath, "thumbnails");
		var destPath = Path.Combine(destDir, uid + ".png");
		Directory.CreateDirectory(destDir);

		var pixels = EngineAssets.Thumbnail(type, realPath, uid, Size)
			?? throw new InvalidOperationException($"The {type} thumbnail of '{realPath}' could not be rendered");

		var settings = new PixelReadSettings(Size, Size, StorageType.Char, PixelMapping.RGBA);
		using var image = new MagickImage(pixels, settings);
		image.Write(destPath, MagickFormat.Png);
		Updated?.Invoke(uid);
		return destPath;
	}
}
