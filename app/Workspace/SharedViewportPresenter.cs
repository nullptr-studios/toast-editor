/**
 * @file SharedViewportPresenter.cs
 * @author Xein
 * @date 15 Oct 2026
 * @brief Shows the engine's viewport frames as shared GPU textures, with no copy through the CPU
 * @ingroup editor_workspace
 */

using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using editor.Engine;

namespace editor.Workspace;

/**
 * @brief Zero-copy viewport path: imports the renderer's swap images into Avalonia's compositor
 *
 * The renderer keeps a small ring of exportable images ("slots"). Each frame it publishes which slot is
 * newest; this class holds that slot, hands it to the compositor, and releases it once the compositor is
 * done. On Windows the images are D3D11 NT handles synchronized with a keyed mutex; elsewhere they're
 * Vulkan opaque file descriptors with a ready/done semaphore pair per slot.
 *
 * When the viewport is resized the renderer starts a new "generation" of slots, and they're imported
 * again. Any failure (no GPU interop, a different adapter, device loss, an import error) logs one warning
 * and sets #Failed; ViewportControl then falls back to reading frames back into a bitmap, which is
 * slower but always works.
 * @mainthread
 * @ingroup editor_workspace
 */
internal sealed class SharedViewportPresenter : IDisposable {
	private readonly Visual m_host;
	private readonly ToastEngine m_engine;
	private readonly Action m_onPresented;
	private readonly Func<bool> m_canPresent;

	private Compositor? m_compositor;
	private ICompositionGpuInterop? m_interop;
	private CompositionDrawingSurface? m_surface;
	private CompositionSurfaceVisual? m_visual;
	private string m_imageType = "";

	private ulong m_generation;
	private uint m_width, m_height;
	/** @var m_height
	 * Frame height of the current generation.
	 */
	private Slot[] m_slots = [];
	private ulong m_lastFrameId;
	private bool m_updating;
	private bool m_starting;
	private bool m_engineSharing;

	/**
	 * @brief One imported image and its semaphores (semaphores only off Windows)
	 * @ingroup editor_workspace
	 */
	private sealed class Slot {
		public ICompositionImportedGpuImage? Image;
		public ICompositionImportedGpuSemaphore? Ready;
		public ICompositionImportedGpuSemaphore? Done;
	}

	/**
	 * @brief Creates an idle presenter; call Start()
	 * @param host        Viewport control
	 * @param engine      Engine
	 * @param onPresented Called when a chained present succeeded
	 * @param canPresent  Whether chaining another present is allowed right now
	 */
	public SharedViewportPresenter(Visual host, ToastEngine engine, Action onPresented, Func<bool> canPresent) {
		m_host = host;
		m_engine = engine;
		m_onPresented = onPresented;
		m_canPresent = canPresent;
	}

	public bool Failed { get; private set; }
	public bool Active { get; private set; }
	private static bool UsesKeyedMutex => OperatingSystem.IsWindows();

	public void Start() {
		if (m_starting || Active || Failed) return;
		m_starting = true;
		_ = StartAsync();
	}

	/**
	 * @brief Gets the compositor's GPU interop, checks the handle types, turns on sharing in the engine
	 *        (matching the compositor's adapter by LUID/UUID), and creates the surface visual
	 * @return Completes when set up or failed
	 */
	private async Task StartAsync() {
		try {
			m_compositor = ElementComposition.GetElementVisual(m_host)?.Compositor;
			m_interop = m_compositor is null ? null : await m_compositor.TryGetCompositionGpuInterop();
			if (m_compositor is null || m_interop is null || !PickHandleTypes(m_interop)) {
				Fail("the compositor has no GPU interop for shared textures");
				return;
			}

			var luid = m_interop.DeviceLuid is { Length: 8 } l ? BitConverter.ToUInt64(l) : 0;
			if (!m_engine.EnableSharedViewport(luid, m_interop.DeviceUuid)) {
				Fail("the renderer can't share textures with the compositor's device");
				return;
			}
			m_engineSharing = true;

			m_surface = m_compositor.CreateDrawingSurface();
			m_visual = m_compositor.CreateSurfaceVisual();
			m_visual.Surface = m_surface;
			ElementComposition.SetElementChildVisual(m_host, m_visual);
			Active = true;
		} catch (Exception e) {
			Fail(e.Message);
		} finally {
			m_starting = false;
		}
	}

	/**
	 * @brief Chooses the platform's handle type and checks the compositor supports it with the needed sync
	 * @param interop Compositor interop
	 * @return False if the platform's path isn't supported
	 */
	private bool PickHandleTypes(ICompositionGpuInterop interop) {
		if (UsesKeyedMutex) {
			m_imageType = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle;
			return interop.SupportedImageHandleTypes.Contains(m_imageType) &&
			       interop.GetSynchronizationCapabilities(m_imageType)
				       .HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex);
		}

		m_imageType = KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaquePosixFileDescriptor;
		return interop.SupportedImageHandleTypes.Contains(m_imageType) &&
		       interop.SupportedSemaphoreTypes.Contains(KnownPlatformGraphicsExternalSemaphoreHandleTypes.VulkanOpaquePosixFileDescriptor) &&
		       interop.GetSynchronizationCapabilities(m_imageType)
			       .HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.Semaphores);
	}

	/**
	 * @brief Logs a warning, switches sharing off in the engine and tears everything down for good
	 * @param reason Text for the log
	 */
	private void Fail(string reason) {
		Log.Warn($"Viewport falls back to reading frames back: {reason}");
		if (m_engineSharing) m_engine.DisableSharedViewport();
		m_engineSharing = false;
		Failed = true;
		Active = false;
		Teardown();
	}

	/**
	 * @brief Per-frame call from ViewportControl: updates the letterbox and presents the newest frame
	 * @return True if a frame was handed to the compositor
	 */
	public bool Tick() {
		if (!Active || m_interop is null || m_surface is null || m_visual is null) return false;
		if (m_interop.IsLost) {
			Fail("the compositor lost its GPU device");
			return false;
		}

		Layout();
		return TryPresentLatest();
	}

	/**
	 * @brief Presents the renderer's newest frame if it's new and no present is in flight
	 * @return True if a present started
	 */
	private bool TryPresentLatest() {
		if (!Active || m_surface is null || m_updating) return false;

		// result: <0 sharing broke, 0 no frame yet, >0 frame describes the newest slot
		var result = m_engine.TryGetSharedViewportFrame(out var frame);
		if (result < 0) {
			Fail("the renderer stopped sharing textures");
			return false;
		}
		if (result == 0 || m_updating) return false;
		if (frame.generation == m_generation && frame.frame_id == m_lastFrameId) return false;

		// a new generation (resize) means new images: import them all before using any
		if (frame.generation != m_generation && !Import(frame)) return false;

		// hold the slot so the renderer won't write into it while the compositor reads; the hold can fail
		// if the renderer already moved on, and then we just wait for the next frame
		var slot = m_slots[frame.slot];
		if (slot.Image is null || !m_engine.HoldSharedViewportSlot(m_generation, frame.slot, frame.frame_id)) return false;

		m_lastFrameId = frame.frame_id;
		m_updating = true;
		_ = PresentAsync(m_generation, frame.slot, slot);
		return true;
	}

	/**
	 * @brief Hands one slot to the compositor, releases it, then tries the next frame at background priority
	 * @param generation Generation the slot belongs to
	 * @param index      Slot index
	 * @param slot       Slot
	 * @return Completes when the compositor has the frame
	 */
	private async Task PresentAsync(ulong generation, uint index, Slot slot) {
		try {
			if (UsesKeyedMutex) {
				await m_surface!.UpdateWithKeyedMutexAsync(slot.Image!, 0, 0);
			} else {
				await m_surface!.UpdateWithSemaphoresAsync(slot.Image!, slot.Ready!, slot.Done!);
			}
		} catch (Exception e) {
			m_engine.ReleaseSharedViewportSlot(generation, index, false);
			m_updating = false;
			Fail($"the compositor could not show a shared frame ({e.Message})");
			return;
		}
		m_engine.ReleaseSharedViewportSlot(generation, index, true);
		m_updating = false;
		// let input run ahead of viewport work
		Dispatcher.UIThread.Post(() => {
			if (Active && m_canPresent() && TryPresentLatest()) m_onPresented();
		}, DispatcherPriority.Background);
	}

	/**
	 * @brief Imports every slot of a new generation, dropping the old ones first
	 * @param frame Frame describing the generation (size, slot count, memory size)
	 * @return False if the engine couldn't export a slot
	 */
	private bool Import(ToastViewportSharedFrame frame) {
		DisposeSlots();
		var slots = new Slot[frame.slot_count];
		for (uint i = 0; i < frame.slot_count; i++) {
			if (!m_engine.ExportSharedViewportSlot(frame.generation, i, out var handles)) return false;

			var properties = new PlatformGraphicsExternalImageProperties {
				Width = (int)frame.width,
				Height = (int)frame.height,
				Format = UsesKeyedMutex ? PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm
					: PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
				MemorySize = frame.memory_size,
				TopLeftOrigin = true,
			};
			var slot = new Slot {
				Image = m_interop!.ImportImage(new PlatformHandle(handles.image, m_imageType), properties),
			};
			if (!UsesKeyedMutex) {
				const string semaphoreType = KnownPlatformGraphicsExternalSemaphoreHandleTypes.VulkanOpaquePosixFileDescriptor;
				slot.Ready = m_interop.ImportSemaphore(new PlatformHandle(handles.ready, semaphoreType));
				slot.Done = m_interop.ImportSemaphore(new PlatformHandle(handles.done, semaphoreType));
			}
			slots[i] = slot;
		}

		m_slots = slots;
		m_generation = frame.generation;
		m_width = frame.width;
		m_height = frame.height;
		return true;
	}

	private void Layout() {
		if (m_visual is null || m_width == 0 || m_height == 0) return;
		var bounds = m_host.Bounds.Size;
		var scale = Math.Min(bounds.Width / m_width, bounds.Height / m_height);
		if (!double.IsFinite(scale) || scale <= 0) return;
		var size = new Vector2((float)(m_width * scale), (float)(m_height * scale));
		var offset = new Vector3((float)((bounds.Width - size.X) / 2), (float)((bounds.Height - size.Y) / 2), 0);
		if (m_visual.Size != size) m_visual.Size = size;
		if (m_visual.Offset != offset) m_visual.Offset = offset;
	}

	private void DisposeSlots() {
		foreach (var slot in m_slots) {
			_ = slot.Image?.DisposeAsync();
			_ = slot.Ready?.DisposeAsync();
			_ = slot.Done?.DisposeAsync();
		}
		m_slots = [];
		m_generation = 0;
	}

	private void Teardown() {
		DisposeSlots();
		if (m_visual is not null) ElementComposition.SetElementChildVisual(m_host, null);
		m_visual = null;
		m_surface?.Dispose();
		m_surface = null;
	}

	public void Dispose() {
		Active = false;
		Teardown();
	}
}
