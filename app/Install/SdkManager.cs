/**
 * @file SdkManager.cs
 * @author Xein
 * @date 12 Dec 2026
 * @brief Downloads, lists and selects engine SDKs, and exports `TOAST_SDK`
 * @ingroup editor_start
 */

// SdkManager.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace editor.Install;

/**
 * @brief One SDK zip published on a GitHub release
 *
 * @param Version      Release version, from the tag with any leading `v` removed
 * @param AssetName    Zip name, `toast-sdk-<version>-windows-x64.zip` or `...-linux-x64.zip`
 * @param DownloadUrl  The asset's `browser_download_url`
 * @return Positional record (doxygen reads it as a constructor)
 *
 * @ingroup editor_start
 */
public sealed record SdkRelease(Version Version, string AssetName, string DownloadUrl);

/**
 * @brief Keeps track of which engine SDK the editor loads, and fetches new ones
 *
 * An SDK is any folder holding `toast_engine.dll` (or `libtoast_engine.so`).
 * There are two kinds. Downloaded SDKs live in `sdk/<version>/` under
 * AppPaths.EngineDir and come from GitHub releases of BuildInfo.SdkRepo. Custom SDKs are folders
 * you point at yourself, usually your own engine build output such as
 * `build/windows/x64/debug`. The choice is stored in `sdk.json` under
 * AppPaths.EngineDir and survives restarts.
 *
 * Whenever the choice changes, the SDK folder is exported as `TOAST_SDK`: to
 * this process, to `HKCU\Environment` on Windows (with a `WM_SETTINGCHANGE`
 * broadcast), and to `~/.config/environment.d/50-toast-sdk.conf` on Linux.
 * Game projects' xmake files read `TOAST_SDK` to find headers and libs.
 *
 * Nothing here locks. Call it from the UI thread; the async methods only await
 * network and disk work and touch the selection after returning to the caller.
 *
 * @code
 * var releases = await SdkManager.FetchReleasesAsync();
 * await SdkManager.InstallAsync(releases[0], new Progress<double>(p => Console.WriteLine($"{p:P0}")));
 * SdkManager.Select(releases[0].Version);
 * var folder = SdkManager.CurrentPath; // <InstallDir>/<version>
 * @endcode
 *
 * @mainthread
 * @see @ref editor_start
 * @ingroup editor_start
 */
public static partial class SdkManager {
	/**
	 * @brief What `sdk.json` stores
	 *
	 * @param Version        Picked downloaded version as a string, or null for "newest installed"
	 * @param CustomPath     Custom SDK folder in use, wins over Version when it still holds an engine binary
	 * @param CustomFolders  Every custom folder ever added, so the SDK manager can list them
	 * @return Positional record (doxygen reads it as a constructor)
	 */
	private sealed record Selection(string? Version, string? CustomPath, List<string>? CustomFolders = null);

	private static readonly HttpClient Http = CreateClient();
	private static Selection s_selection = LoadSelection();

	public static event Action? Changed;

	public static string InstallDir { get; } = Path.Combine(AppPaths.EngineDir, "sdk");

	public static string EngineFile => OperatingSystem.IsWindows() ? "toast_engine.dll" : "libtoast_engine.so";

	private static string SelectionFile => Path.Combine(AppPaths.EngineDir, "sdk.json");

	private static string PlatformAsset => OperatingSystem.IsWindows() ? "windows-x64" : "linux-x64";

	static SdkManager() {
		ExportEnvironment();
	}

	/**
	 * @brief Builds the HTTP client with the GitHub headers the API wants
	 * @return A client with a 10 minute timeout and the `toast-engine-editor` user agent
	 */
	private static HttpClient CreateClient() {
		var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
		c.DefaultRequestHeaders.UserAgent.ParseAdd("toast-engine-editor");
		c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
		return c;
	}

	/**
	 * @brief Checks whether a folder holds the engine binary directly (not in a subfolder)
	 * @param folder  Folder to test; null or empty returns false
	 * @return True if `folder/EngineFile` exists
	 */
	public static bool IsSdk(string? folder) =>
		!string.IsNullOrEmpty(folder) && File.Exists(Path.Combine(folder, EngineFile));

	/**
	 * @brief Returns where a downloaded version lives, `<InstallDir>/<version>`, whether it exists or not
	 * @param version  SDK version
	 * @return Absolute folder path
	 */
	public static string VersionFolder(Version version) => Path.Combine(InstallDir, version.ToString());

	/**
	 * @brief Lists the downloaded SDKs, newest first
	 *
	 * Only folders under InstallDir whose name parses as a version and that
	 * hold the engine binary count. A half-extracted folder doesn't.
	 *
	 * @return Installed versions in descending order; empty if none
	 */
	public static IReadOnlyList<Version> Installed() {
		if (!Directory.Exists(InstallDir)) return [];
		return Directory.EnumerateDirectories(InstallDir)
			.Where(IsSdk)
			.Select(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : null)
			.OfType<Version>()
			.OrderDescending()
			.ToList();
	}

	public static bool IsCustom => s_selection.CustomPath != null && IsSdk(s_selection.CustomPath);

	public static string? CustomPath => IsCustom ? Path.GetFullPath(s_selection.CustomPath!) : null;

	public static IReadOnlyList<string> CustomFolders {
		get {
			var folders = s_selection.CustomFolders ?? [];
			return s_selection.CustomPath is { } inUse && !folders.Any(f => SamePath(f, inUse)) ? [.. folders, inUse] : folders;
		}
	}

	/**
	 * @brief Downloaded version in use, or null
	 *
	 * Null when a custom SDK is in use. Otherwise it's the version saved in
	 * `sdk.json` if that folder still exists, else the newest installed one,
	 * else null (nothing downloaded).
	 */
	public static Version? CurrentVersion {
		get {
			if (IsCustom) return null;
			if (Version.TryParse(s_selection.Version, out var selected) && IsSdk(VersionFolder(selected))) return selected;
			return Installed().FirstOrDefault();
		}
	}

	public static string? CurrentPath => CustomPath ?? (CurrentVersion is { } v ? VersionFolder(v) : null);

	public static string Label => VersionLabel is { Length: > 0 } version ? $"Toast Engine {version}" : "Toast Engine (no SDK installed)";

	public static string VersionLabel => EngineLabel is { Length: > 0 } engine ? $"{engine} ({BuildInfo.ReleaseName ?? "CUSTOM"})" : "";

	/// CUSTOM for a custom SDK, v3.1.0 style for a downloaded one, empty when there is none
	private static string EngineLabel => IsCustom ? "CUSTOM" : CurrentVersion is { } v ? $"v{v}" : "";

	/**
	 * @brief Switches to a downloaded SDK and clears any custom selection
	 * @param version  Must already be installed
	 * @throws DirectoryNotFoundException if the version isn't downloaded
	 */
	public static void Select(Version version) {
		if (!IsSdk(VersionFolder(version))) throw new DirectoryNotFoundException($"SDK {version} is not installed");
		Save(s_selection with { Version = version.ToString(), CustomPath = null });
	}

	/**
	 * @brief Switches to a custom SDK folder and remembers it in the custom list
	 * @param folder  Folder holding EngineFile, stored as a full path
	 * @throws FileNotFoundException if the folder has no engine binary
	 */
	public static void SelectCustom(string folder) {
		if (!IsSdk(folder)) throw new FileNotFoundException($"{EngineFile} was not found in {folder}");
		var full = Path.GetFullPath(folder);
		var folders = CustomFolders.Where(f => !SamePath(f, full)).Append(full).ToList();
		Save(s_selection with { CustomPath = full, CustomFolders = folders });
	}

	/**
	 * @brief Forgets a custom folder, nothing on disk is deleted
	 *
	 * If it was the one in use, the editor drops back to the downloaded SDK.
	 *
	 * @param folder  Folder to drop; compared case-insensitively, trailing slashes ignored
	 */
	public static void RemoveCustom(string folder) {
		var folders = CustomFolders.Where(f => !SamePath(f, folder)).ToList();
		var inUse = s_selection.CustomPath != null && SamePath(s_selection.CustomPath, folder);
		Save(s_selection with { CustomPath = inUse ? null : s_selection.CustomPath, CustomFolders = folders });
	}

	/**
	 * @brief Deletes a downloaded SDK folder
	 *
	 * If it was the selected version, the selection resets to "newest
	 * installed". Throws whatever Directory.Delete throws, for example when a
	 * running engine still has the DLL open.
	 *
	 * @param version  Version to delete
	 */
	public static void Uninstall(Version version) {
		var folder = VersionFolder(version);
		if (Directory.Exists(folder)) Directory.Delete(folder, true);
		Save(Version.TryParse(s_selection.Version, out var selected) && selected == version
			? s_selection with { Version = null }
			: s_selection);
	}

	/**
	 * @brief Compares two folder paths after normalizing them, case-insensitive on every platform
	 * @param a  First path
	 * @param b  Second path
	 * @return True if they name the same folder
	 */
	private static bool SamePath(string a, string b) =>
		string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

	/**
	 * @brief Sets `TOAST_SDK` to CurrentPath for this process and stores it for the user
	 *
	 * Does nothing when there's no SDK. Failure to persist (no registry
	 * access, read-only home) is only traced; the process variable is still set.
	 */
	public static void ExportEnvironment() {
		if (CurrentPath is not { } sdk) return;
		Environment.SetEnvironmentVariable("TOAST_SDK", sdk);

		try {
			if (OperatingSystem.IsWindows()) PersistWindows(sdk);
			else PersistLinux(sdk);
		} catch (Exception e) {
			Trace.WriteLine($"[SdkManager] could not store TOAST_SDK: {e.Message}");
		}
	}

	/**
	 * @brief Writes `TOAST_SDK` to `HKCU\Environment` and broadcasts `WM_SETTINGCHANGE`
	 *
	 * Skips the write when the value is already right. Already-open terminals
	 * keep the old value; new ones started from Explorer see the new one.
	 *
	 * @param sdk  SDK folder
	 */
	[SupportedOSPlatform("windows")]
	private static void PersistWindows(string sdk) {
		using var key = Registry.CurrentUser.OpenSubKey("Environment", true);
		if (key is null || key.GetValue("TOAST_SDK") as string == sdk) return;
		key.SetValue("TOAST_SDK", sdk, RegistryValueKind.String);
		// broadcast so explorer and its children see the env change
		SendMessageTimeout(new IntPtr(0xffff), 0x1A, IntPtr.Zero, "Environment", 2, 1000, out _);
	}

	/**
	 * @brief Writes `~/.config/environment.d/50-toast-sdk.conf`
	 *
	 * systemd picks it up at the next login. Shell rc files aren't touched, so
	 * a terminal session that doesn't go through systemd won't see it.
	 *
	 * @param sdk  SDK folder
	 */
	private static void PersistLinux(string sdk) {
		var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "environment.d");
		Directory.CreateDirectory(dir);
		File.WriteAllText(Path.Combine(dir, "50-toast-sdk.conf"), $"TOAST_SDK={sdk}\n");
	}

	/**
	 * @brief Win32 `SendMessageTimeoutW`, used to broadcast the environment change
	 * @param window   Target, `HWND_BROADCAST` (0xffff)
	 * @param message  `WM_SETTINGCHANGE` (0x1A)
	 * @param wParam   Unused, zero
	 * @param lParam   `"Environment"`
	 * @param flags    `SMTO_ABORTIFHUNG` (2)
	 * @param timeout  Per-window timeout in ms; we pass 1000
	 * @param result   Ignored
	 * @return Nonzero on success; ignored
	 */
	[LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW", StringMarshalling = StringMarshalling.Utf16)]
	private static partial IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

	/**
	 * @brief Replaces the selection, writes `sdk.json`, re-exports `TOAST_SDK` and raises Changed
	 * @param selection  New selection, kept in memory even if the file write fails
	 */
	private static void Save(Selection selection) {
		s_selection = selection;
		try {
			Directory.CreateDirectory(AppPaths.EngineDir);
			File.WriteAllText(SelectionFile, JsonSerializer.Serialize(selection));
		} catch (Exception e) {
			Trace.WriteLine($"[SdkManager] could not save the selection: {e.Message}");
		}
		ExportEnvironment();
		Changed?.Invoke();
	}

	/**
	 * @brief Reads `sdk.json`
	 * @return The saved selection, or an empty one if the file is missing or corrupt
	 */
	private static Selection LoadSelection() {
		try {
			if (File.Exists(SelectionFile))
				return JsonSerializer.Deserialize<Selection>(File.ReadAllText(SelectionFile)) ?? new Selection(null, null);
		} catch (Exception e) {
			Trace.WriteLine($"[SdkManager] could not read the selection: {e.Message}");
		}
		return new Selection(null, null);
	}

	/**
	 * @brief Asks GitHub for the last 50 releases and returns those with an SDK zip for this platform
	 *
	 * Drafts and prereleases are skipped, as are tags that don't parse as a
	 * version. Unauthenticated, so GitHub's 60 requests an hour limit applies.
	 *
	 * @return Releases newest first
	 * @throws HttpRequestException on network or HTTP errors; callers show the message
	 */
	public static async Task<IReadOnlyList<SdkRelease>> FetchReleasesAsync() {
		var json = await Http.GetStringAsync($"https://api.github.com/repos/{BuildInfo.SdkRepo}/releases?per_page=50");
		using var doc = JsonDocument.Parse(json);
		var releases = new List<SdkRelease>();
		// Keep only stable, version-tagged releases that carry this platform's
		// zip. Editor-only releases (installer but no SDK zip) drop out here.
		foreach (var release in doc.RootElement.EnumerateArray()) {
			if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
			if (!Version.TryParse(release.GetProperty("tag_name").GetString()?.TrimStart('v'), out var version)) continue;

			var wanted = $"toast-sdk-{version}-{PlatformAsset}.zip";
			foreach (var asset in release.GetProperty("assets").EnumerateArray()) {
				if (asset.GetProperty("name").GetString() != wanted) continue;
				releases.Add(new SdkRelease(version, wanted, asset.GetProperty("browser_download_url").GetString()!));
				break;
			}
		}
		return releases.OrderByDescending(r => r.Version).ToList();
	}

	/**
	 * @brief Returns the newest release if it's newer than the SDK in use, or if no SDK is installed
	 *
	 * Always null while a custom SDK is selected: we assume you're building the
	 * engine yourself. Network errors are traced and return null.
	 *
	 * @return The release to offer, or null
	 */
	public static async Task<SdkRelease?> CheckForUpdateAsync() {
		if (IsCustom) return null;
		try {
			var latest = (await FetchReleasesAsync()).FirstOrDefault();
			if (latest is null) return null;
			return CurrentVersion is { } current && latest.Version <= current ? null : latest;
		} catch (Exception e) {
			Trace.WriteLine($"[SdkManager] update check failed: {e.Message}");
			return null;
		}
	}

	/**
	 * @brief Downloads and unpacks a release into `<InstallDir>/<version>`, doesn't select it
	 *
	 * The zip goes to `%TEMP%/toast-sdk/<version>/`, is extracted next to it,
	 * checked for EngineFile at its root, then moved into place (copied if the
	 * move crosses drives). An existing folder for the same version is
	 * replaced. Call Select() afterwards to use it.
	 *
	 * @param release   Release from FetchReleasesAsync()
	 * @param progress  Receives 0..1 while downloading; not reported during extraction, or at all when the server sends no Content-Length
	 * @return Task that finishes once the SDK folder is in place
	 * @throws InvalidDataException if the zip has no engine binary at its root
	 */
	public static async Task InstallAsync(SdkRelease release, IProgress<double>? progress = null) {
		// Start from a clean temp folder per version, so leftovers of a canceled
		// or crashed download can't mix into this one.
		var temp = Path.Combine(Path.GetTempPath(), "toast-sdk", release.Version.ToString());
		if (Directory.Exists(temp)) Directory.Delete(temp, true);
		Directory.CreateDirectory(temp);

		// Stream the zip to disk in 80 KiB chunks. Headers-only completion lets us
		// read Content-Length up front and report progress as bytes arrive.
		var zip = Path.Combine(temp, release.AssetName);
		using (var response = await Http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead)) {
			response.EnsureSuccessStatusCode();
			var total = response.Content.Headers.ContentLength ?? -1;
			await using var src = await response.Content.ReadAsStreamAsync();
			await using var dst = File.Create(zip);
			var buffer = new byte[81920];
			long read = 0;
			int n;
			while ((n = await src.ReadAsync(buffer)) > 0) {
				await dst.WriteAsync(buffer.AsMemory(0, n));
				read += n;
				if (total > 0) progress?.Report((double)read / total);
			}
		}

		// Extract off the UI thread into a staging folder and validate it there.
		// The real install folder is never touched until we know the zip is a
		// usable SDK, so a bad asset can't destroy a working install.
		var staged = Path.Combine(temp, "extracted");
		await Task.Run(() => ZipFile.ExtractToDirectory(zip, staged));
		if (!IsSdk(staged)) throw new InvalidDataException($"{release.AssetName} has no {EngineFile}");

		// Swap into place. Move is atomic on one volume; when temp lives on another
		// drive Move throws IOException and we fall back to a recursive copy.
		Directory.CreateDirectory(InstallDir);
		var target = VersionFolder(release.Version);
		if (Directory.Exists(target)) Directory.Delete(target, true);
		try {
			Directory.Move(staged, target);
		} catch (IOException) {
			CopyDirectory(staged, target);
		}
		Directory.Delete(temp, true);
	}

	/**
	 * @brief Recursive copy, the fallback when Directory.Move can't cross volumes
	 * @param source       Folder to copy from
	 * @param destination  Folder to create; must not already contain the files
	 */
	private static void CopyDirectory(string source, string destination) {
		Directory.CreateDirectory(destination);
		foreach (var file in Directory.EnumerateFiles(source))
			File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
		foreach (var dir in Directory.EnumerateDirectories(source))
			CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
	}
}
