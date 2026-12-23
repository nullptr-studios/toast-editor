/**
 * @file NodeThumbnails.cs
 * @author Xein
 * @date 27 Sep 2026
 * @brief Prefab thumbnails captured from the viewport after a save
 * @ingroup editor_assets
 */

using System;
using System.IO;
using Avalonia.Threading;
using editor.Engine;
using ImageMagick;

namespace editor.Assets;

/**
 * @brief Grabs the current viewport frame and stores it as the thumbnail of a `.tnode`
 *
 * The thumbnail is whatever the viewport shows when the save finishes,
 * camera angle and gizmos included; there's no dedicated thumbnail render.
 *
 * @ingroup editor_assets
 * @mainthread
 */
public static class NodeThumbnails {
	private const int Width = 122;
	private const int Height = 110;

	private static byte[] s_buffer = [];

	public static event Action<string>? Updated;

	private const int ReadbackAttempts = 60;

	/**
	 * @brief Requests a readback and polls for it every 16 ms until it arrives or about a second passes
	 * @param engine  Running engine; null does nothing
	 * @param uid     Prefab UID; null or empty does nothing
	 */
	public static void Capture(ToastEngine? engine, string? uid) {
		if (engine is null || string.IsNullOrEmpty(uid)) return;

		engine.RequestViewportReadback();
		var attempts = 0;
		var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
		timer.Tick += (_, _) => {
			if (TryCapture(engine, uid) || ++attempts >= ReadbackAttempts) timer.Stop();
		};
		timer.Start();
	}

	/**
	 * @brief One poll: sizes the buffer on the first -1 reply, copies the frame and writes the PNG
	 * @param engine  Engine
	 * @param uid     Prefab UID
	 * @return True when done (written or failed to write), false to keep polling
	 */
	private static bool TryCapture(ToastEngine engine, string uid) {
		// A zero-sized call returns -1 with the frame size, which tells us how
		// big the buffer has to be.
		var result = engine.TryGetViewportFrame(IntPtr.Zero, 0, out var frame);
		if (result == -1) {
			var bytes = (int)(frame.row_pitch * frame.height);
			if (s_buffer.Length < bytes) s_buffer = new byte[bytes];
			unsafe {
				fixed (byte* dst = s_buffer) result = engine.TryGetViewportFrame((IntPtr)dst, (uint)s_buffer.Length, out frame);
			}
		}
		if (result != 1 || frame.width == 0 || frame.height == 0) return false;

		try {
			Write(uid, s_buffer, (int)frame.width, (int)frame.height, (int)frame.row_pitch);
			Updated?.Invoke(uid);
		} catch (Exception e) {
			Log.Warn($"Could not write the thumbnail of {uid}: {e.Message}");
		}
		return true;
	}

	/**
	 * @brief Packs rows, center-crops to 122:110, scales to 122 by 110 and writes the PNG without alpha
	 * @param uid     Prefab UID
	 * @param bgra    Frame pixels, BGRA
	 * @param width   Frame width
	 * @param height  Frame height
	 * @param pitch   Bytes per row in @p bgra
	 */
	private static void Write(string uid, byte[] bgra, int width, int height, int pitch) {
		var destDir = Path.Combine(ProjectContext.CachePath, "thumbnails");
		Directory.CreateDirectory(destDir);

		var packed = new byte[width * height * 4];
		for (var y = 0; y < height; y++) Buffer.BlockCopy(bgra, y * pitch, packed, y * width * 4, width * 4);

		var settings = new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.BGRA);
		using var image = new MagickImage(packed, settings);
		image.Alpha(AlphaOption.Off);
		var cropW = Math.Min(width, height * Width / Height);
		var cropH = Math.Min(height, width * Height / Width);
		image.Crop(new MagickGeometry((width - cropW) / 2, (height - cropH) / 2, (uint)cropW, (uint)cropH));
		image.ResetPage();
		image.Resize(new MagickGeometry(Width, Height) { IgnoreAspectRatio = true });
		image.Write(Path.Combine(destDir, uid + ".png"), MagickFormat.Png);
	}
}
