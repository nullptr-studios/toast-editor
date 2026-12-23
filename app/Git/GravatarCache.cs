/**
 * @file GravatarCache.cs
 * @author Xein
 * @date 10 Oct 2026
 * @brief Downloads and caches the avatars shown next to lock owners
 * @ingroup editor_git
 */

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using editor.Assets;

namespace editor.Git;

/**
 * @brief Avatar lookup: Gravatar by email first, then the GitHub profile picture by login
 *
 * Each picture is 64 px, cached in memory for the session and on disk in
 * `cache://avatars/` (the project's `.toast/avatars/`) for 7 days. Requests
 * time out after 10 s. Any failure returns null and the row shows colored
 * initials instead.
 *
 * Heads-up on privacy: this sends the MD5 of each lock owner's email to
 * gravatar.com and their login to github.com.
 *
 * @threadsafe In-memory cache is a ConcurrentDictionary of tasks, so parallel asks share one download.
 * @ingroup editor_git
 */
public static class GravatarCache {
	private static readonly TimeSpan s_diskLifetime = TimeSpan.FromDays(7);
	private static readonly HttpClient s_http = CreateClient();
	private static readonly ConcurrentDictionary<string, Task<Bitmap?>> s_cache = new();

	/**
	 * @brief Gets an avatar
	 * @param email        Email for Gravatar, or null
	 * @param githubLogin  GitHub login for the fallback; ignored unless it looks like a valid login (1 to 39 letters, digits, `-`, `_`)
	 * @return The bitmap, or null when there's none
	 */
	public static Task<Bitmap?> GetAsync(string? email, string? githubLogin = null) {
		var login = githubLogin is not null && IsValidLogin(githubLogin) ? githubLogin : null;
		if (string.IsNullOrWhiteSpace(email) && login is null) return Task.FromResult<Bitmap?>(null);

		var key = (string.IsNullOrWhiteSpace(email) ? "" : Hash(email)) + "|" + login?.ToLowerInvariant();
		return s_cache.GetOrAdd(key, _ => Load(email, login));
	}

	/**
	 * @brief Gravatar hash of an email: MD5 of the trimmed, lower-cased address, as lower-case hex
	 * @param email  Email
	 * @return 32 hex characters
	 */
	public static string Hash(string email) {
		var bytes = MD5.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()));
		return Convert.ToHexString(bytes).ToLowerInvariant();
	}

	/**
	 * @brief Makes the shared HTTP client
	 * @return Client with a 10 s timeout and a User-Agent (GitHub refuses requests without one)
	 */
	private static HttpClient CreateClient() {
		var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
		client.DefaultRequestHeaders.UserAgent.ParseAdd("ToastEditor/1.0");
		return client;
	}

	/**
	 * @brief Checks that a name can be a GitHub login before putting it in a URL
	 * @param login  Candidate
	 * @return True for 1 to 39 ASCII letters, digits, `-` or `_`
	 */
	private static bool IsValidLogin(string login) {
		return login.Length is > 0 and <= 39 && login.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
	}

	/**
	 * @brief Tries Gravatar (with `d=404` so a missing avatar is a 404, not a default picture), then GitHub
	 * @param email        Email or null
	 * @param githubLogin  Login or null
	 * @return The first picture found, or null
	 */
	private static async Task<Bitmap?> Load(string? email, string? githubLogin) {
		if (!string.IsNullOrWhiteSpace(email)) {
			var hash = Hash(email);
			// d=404 so an address without a gravatar answers 404
			var bitmap = await Fetch("gravatar_" + hash, $"https://www.gravatar.com/avatar/{hash}?s=64&d=404");
			if (bitmap is not null) return bitmap;
		}

		return githubLogin is null
			? null
			: await Fetch("github_" + githubLogin.ToLowerInvariant(), $"https://github.com/{githubLogin}.png?size=64");
	}

	/**
	 * @brief Loads a picture from the disk cache if it's under 7 days old, else downloads it and writes the cache
	 * @param name  Cache file name without extension
	 * @param url   Download URL
	 * @return The bitmap, or null on any failure
	 */
	private static async Task<Bitmap?> Fetch(string name, string url) {
		try {
			var path = ProjectContext.IsInitialized ? Path.Combine(ProjectContext.CachePath, "avatars", name + ".img") : null;

			if (path is not null && File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < s_diskLifetime)
				return new Bitmap(path);

			using var response = await s_http.GetAsync(url);
			if (!response.IsSuccessStatusCode) return null;

			var data = await response.Content.ReadAsByteArrayAsync();
			var bitmap = new Bitmap(new MemoryStream(data));
			if (path is not null) {
				Directory.CreateDirectory(Path.GetDirectoryName(path)!);
				await File.WriteAllBytesAsync(path, data);
			}

			return bitmap;
		} catch {
			// initials are shown instead
			return null;
		}
	}
}
