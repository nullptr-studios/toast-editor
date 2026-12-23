/**
 * @file AssetStore.cs
 * @author Xein
 * @date 8 Nov 2026
 * @brief SQLite cache of every asset's `.meta`, plus artwork import records, and the export of the runtime `game.db`
 * @ingroup editor_assets
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace editor.Assets;

/**
 * @brief One row of the `assets` table
 * @param Uid         Asset UID
 * @param Type        Asset type
 * @param Db          Scheme without `://` (`assets`, `core`, ...)
 * @param Path        Path inside the database, forward slashes
 * @param ArtworkId   Artwork row it was imported from, or null
 * @param OutputName  File name the importer gave it, or null
 * @param OutputHash  Hash right after import, or null
 * @param CreatedAt   From the meta
 * @param ModifiedAt  From the meta, or null
 * @return The record
 * @ingroup editor_assets
 */
public sealed record AssetRecord(
	string Uid, string Type, string Db, string Path,
	string? ArtworkId, string? OutputName, string? OutputHash,
	string CreatedAt, string? ModifiedAt) {
	public string Virtual => $"{Db}://{Path}";
	public bool IsCore => Db == AssetStore.CoreDb;
}

/**
 * @brief One row of the `artwork` table: a source file that was imported
 * @param Id    Row id (a UID)
 * @param Uri   Source virtual path (`artwork://...`)
 * @param Hash  Source hash at the last import, or null for old records
 * @return The record
 * @ingroup editor_assets
 */
public sealed record ArtworkRecord(string Id, string Uri, string? Hash);

/**
 * @brief The asset cache database at `.toast/cache/assets.db`
 *
 * It's a cache: `.meta` files are the truth and Sync() brings the tables in
 * line with them, rereading only metas whose write time changed. Artwork
 * rows (source, hash) and the per-asset output name and hash have no other
 * home though, so deleting the file loses import tracking (the meta
 * `source` brings the artwork link back but not the hashes).
 *
 * Tables: `artwork(id, uri, hash)` and `assets(uid, type, db, path,
 * artwork_id, output_name, output_hash, created_at, modified_at,
 * meta_mtime)`. A schema version mismatch drops and recreates everything.
 *
 * All access goes through one connection behind a lock. Every method is a
 * no-op (or returns empty) while closed.
 *
 * @ingroup editor_assets
 * @threadsafe
 * @see editor_assets
 */
public static class AssetStore {
	public const string CoreDb = "core";
	public const string RuntimeDatabaseName = "game.db";
	private const int SchemaVersion = 2;
	private static readonly object s_lock = new();
	private static SqliteConnection? s_db;
	public static bool IsOpen => s_db is not null;

	public static void Open() {
		Close();
		var path = Path.Combine(ProjectContext.EngineCachePath, "assets.db");
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);

		lock (s_lock) {
			s_db = new SqliteConnection($"Data Source={path};Pooling=False");
			s_db.Open();
			Exec("PRAGMA journal_mode = WAL");
			Exec("PRAGMA foreign_keys = ON");
			Exec("PRAGMA synchronous = NORMAL");
			EnsureSchema();
		}
	}

	public static void Close() {
		lock (s_lock) {
			s_db?.Dispose();
			s_db = null;
		}
	}

	private static void EnsureSchema() {
		if (Scalar<long>("PRAGMA user_version") != SchemaVersion) {
			Exec("DROP TABLE IF EXISTS asset_tags");
			Exec("DROP TABLE IF EXISTS assets");
			Exec("DROP TABLE IF EXISTS artwork");
			Exec("DROP TABLE IF EXISTS meta");
		}

		Exec("""
		     CREATE TABLE IF NOT EXISTS artwork (
		       id   TEXT PRIMARY KEY,
		       uri  TEXT NOT NULL UNIQUE,
		       hash TEXT
		     )
		     """);
		Exec("""
		     CREATE TABLE IF NOT EXISTS assets (
		       uid         TEXT PRIMARY KEY,
		       type        TEXT NOT NULL,
		       db          TEXT NOT NULL,
		       path        TEXT NOT NULL,
		       artwork_id  TEXT REFERENCES artwork(id) ON DELETE SET NULL,
		       output_name TEXT,
		       output_hash TEXT,
		       created_at  TEXT NOT NULL,
		       modified_at TEXT,
		       meta_mtime  INTEGER NOT NULL DEFAULT 0,
		       UNIQUE (db, path)
		     )
		     """);
		Exec("CREATE INDEX IF NOT EXISTS assets_artwork ON assets(artwork_id)");
		Exec("CREATE INDEX IF NOT EXISTS assets_type ON assets(type)");
		Exec($"PRAGMA user_version = {SchemaVersion}");
	}

	/**
	 * @brief Brings the `assets` table in line with the `.meta` files on disk
	 *
	 * Cost is one directory walk plus a stat per meta; only new or changed
	 * metas are parsed. Called often (before most queries in AssetDatabase).
	 *
	 * @return True when any row changed
	 */
	public static bool Sync() {
		lock (s_lock) {
			if (s_db is null) return false;

			// Rows we have, keyed by virtual path, with the meta time we saw.
			var known = Query("SELECT uid, db, path, meta_mtime FROM assets",
				r => (Uid: r.GetString(0), Virtual: $"{r.GetString(1)}://{r.GetString(2)}", Mtime: r.GetInt64(3)));
			var byVirtual = known.ToDictionary(k => k.Virtual, k => k, StringComparer.Ordinal);

			// Walk every tracked root. Unchanged metas just mark their UID seen;
			// new or touched ones are queued for parsing.
			var seen = new HashSet<string>(StringComparer.Ordinal);
			var fresh = new List<(string Meta, string Virtual, long Mtime)>();
			foreach (var root in ProjectContext.AllRoots) {
				if (!Directory.Exists(root)) continue;
				foreach (var meta in Directory.EnumerateFiles(root, "*.meta", SearchOption.AllDirectories)) {
					var virtualPath = ProjectContext.ToVirtual(meta[..^".meta".Length]);
					if (virtualPath is null || !TrySplit(virtualPath, out var scheme, out _) || !IsTrackedScheme(scheme)) continue;

					var mtime = File.GetLastWriteTimeUtc(meta).Ticks;
					if (byVirtual.TryGetValue(virtualPath, out var row) && row.Mtime == mtime) {
						seen.Add(row.Uid);
						continue;
					}

					fresh.Add((meta, virtualPath, mtime));
				}
			}

			// Upsert the queued metas in one transaction. A different UID at the
			// same path is replaced; the same UID at a new path is a move.
			var changed = false;
			using var tx = s_db.BeginTransaction();
			foreach (var (meta, virtualPath, mtime) in fresh) {
				var header = MetaFile.ReadHeader(meta);
				if (header is null || !TrySplit(virtualPath, out var db, out var path)) continue;

				string? artworkId = null;
				if (header.Source is { Length: > 0 } source) artworkId = UpsertArtworkRow(source);

				Exec("DELETE FROM assets WHERE db = @db AND path = @path AND uid <> @uid", ("@db", db), ("@path", path), ("@uid", header.Uid));
				Exec("""
				     INSERT INTO assets (uid, type, db, path, artwork_id, created_at, modified_at, meta_mtime)
				     VALUES (@uid, @type, @db, @path, @artwork, @created, @modified, @mtime)
				     ON CONFLICT(uid) DO UPDATE SET
				       type = excluded.type, db = excluded.db, path = excluded.path, artwork_id = excluded.artwork_id,
				       created_at = excluded.created_at, modified_at = excluded.modified_at, meta_mtime = excluded.meta_mtime
				     """,
					("@uid", header.Uid), ("@type", header.Type), ("@db", db), ("@path", path), ("@artwork", artworkId),
					("@created", header.CreatedAt), ("@modified", header.ModifiedAt), ("@mtime", mtime));
				seen.Add(header.Uid);
				changed = true;
			}

			// Rows whose meta is gone are deleted, then orphan artwork rows.
			foreach (var (uid, _, _) in known.Select(k => (k.Uid, k.Virtual, k.Mtime)))
				if (!seen.Contains(uid)) {
					Exec("DELETE FROM assets WHERE uid = @uid", ("@uid", uid));
					changed = true;
				}

			if (changed) Exec("DELETE FROM artwork WHERE id NOT IN (SELECT artwork_id FROM assets WHERE artwork_id IS NOT NULL)");
			tx.Commit();
			return changed;
		}
	}

	/**
	 * @brief Asset by UID
	 * @param uid  UID
	 * @return Row, or null
	 */
	public static AssetRecord? ByUid(string uid) {
		lock (s_lock) {
			return s_db is null ? null : Query(AssetSelect + " WHERE uid = @uid", ReadAsset, ("@uid", uid)).FirstOrDefault();
		}
	}

	/**
	 * @brief Asset by virtual path (case-sensitive)
	 * @param virtualPath  Path
	 * @return Row, or null
	 */
	public static AssetRecord? ByVirtual(string virtualPath) {
		if (!TrySplit(virtualPath, out var db, out var path)) return null;
		lock (s_lock) {
			return s_db is null
				? null
				: Query(AssetSelect + " WHERE db = @db AND path = @path", ReadAsset, ("@db", db), ("@path", path)).FirstOrDefault();
		}
	}

	/**
	 * @brief Every asset, by db then path
	 * @return Rows
	 */
	public static IReadOnlyList<AssetRecord> ListAll() {
		lock (s_lock) {
			return s_db is null ? [] : Query(AssetSelect + " ORDER BY db, path", ReadAsset);
		}
	}

	/**
	 * @brief Every asset of a type (asset pickers use this)
	 * @param type  Asset type
	 * @return Rows
	 */
	public static IReadOnlyList<AssetRecord> ListByType(string type) {
		lock (s_lock) {
			return s_db is null ? [] : Query(AssetSelect + " WHERE type = @type ORDER BY db, path", ReadAsset, ("@type", type));
		}
	}

	/**
	 * @brief Assets directly in a folder (not subfolders), sorted by path ignoring case
	 * @param virtualDir  Folder, e.g. `assets://ui`
	 * @return Rows
	 */
	public static IReadOnlyList<AssetRecord> ListDirectory(string virtualDir) {
		if (!TrySplit(virtualDir, out var db, out var dir)) return [];
		dir = dir.Trim('/');
		lock (s_lock) {
			if (s_db is null) return [];
			var prefix = dir.Length == 0 ? "" : dir + "/";
			var rows = Query(AssetSelect + " WHERE db = @db AND path LIKE @like ESCAPE '\\'", ReadAsset,
				("@db", db), ("@like", EscapeLike(prefix) + "%"));
			return rows.Where(r => r.Path.IndexOf('/', prefix.Length) < 0).OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
		}
	}

	/**
	 * @brief Assets produced from an artwork source
	 * @param artworkUri  Source path
	 * @return Rows
	 */
	public static IReadOnlyList<AssetRecord> OutputsOf(string artworkUri) {
		lock (s_lock) {
			return s_db is null
				? []
				: Query(AssetSelect + " WHERE artwork_id = (SELECT id FROM artwork WHERE uri = @uri) ORDER BY path", ReadAsset, ("@uri", artworkUri));
		}
	}

	/**
	 * @brief Artwork row by source path
	 * @param uri  Source path
	 * @return Row, or null
	 */
	public static ArtworkRecord? ArtworkByUri(string uri) {
		lock (s_lock) {
			return s_db is null ? null : Query(ArtworkSelect + " WHERE uri = @uri", ReadArtwork, ("@uri", uri)).FirstOrDefault();
		}
	}

	/**
	 * @brief Every artwork row
	 * @return Rows by uri
	 */
	public static IReadOnlyList<ArtworkRecord> AllArtwork() {
		lock (s_lock) {
			return s_db is null ? [] : Query(ArtworkSelect + " ORDER BY uri", ReadArtwork);
		}
	}

	/**
	 * @brief Gets or creates the artwork row for a source
	 * @param uri  Source path
	 * @return Row id, "" when closed
	 */
	public static string UpsertArtwork(string uri) {
		lock (s_lock) {
			return s_db is null ? "" : UpsertArtworkRow(uri);
		}
	}

	/**
	 * @brief Stores a source's hash
	 * @param uri   Source path
	 * @param hash  Hash, or null
	 */
	public static void SetArtworkHash(string uri, string? hash) {
		lock (s_lock) {
			if (s_db is null) return;
			Exec("UPDATE artwork SET hash = @hash WHERE uri = @uri", ("@hash", hash), ("@uri", uri));
		}
	}

	/**
	 * @brief Stores an asset's import output info, the row must already exist (Sync() first)
	 * @param uid        Asset UID
	 * @param name       Output file name
	 * @param hash       Output hash
	 * @param artworkId  Artwork row, or null to keep the current link
	 */
	public static void SetOutputInfo(string uid, string? name, string? hash, string? artworkId = null) {
		lock (s_lock) {
			if (s_db is null) return;
			Exec("UPDATE assets SET output_name = @name, output_hash = @hash, artwork_id = COALESCE(@artwork, artwork_id) WHERE uid = @uid",
				("@name", name), ("@hash", hash), ("@artwork", artworkId), ("@uid", uid));
		}
	}

	/**
	 * @brief Moves an artwork record to a new source path; merges into an existing record there (keeping its hash if
	 * set)
	 * @param oldUri  Old path
	 * @param newUri  New path
	 */
	public static void RenameArtwork(string oldUri, string newUri) {
		lock (s_lock) {
			if (s_db is null) return;
			var from = Query(ArtworkSelect + " WHERE uri = @uri", ReadArtwork, ("@uri", oldUri)).FirstOrDefault();
			if (from is null) return;
			if (Query(ArtworkSelect + " WHERE uri = @uri", ReadArtwork, ("@uri", newUri)).FirstOrDefault() is { } clash && clash.Id != from.Id) {
				Exec("UPDATE assets SET artwork_id = @to WHERE artwork_id = @from", ("@to", clash.Id), ("@from", from.Id));
				Exec("UPDATE artwork SET hash = COALESCE(hash, @hash) WHERE id = @id", ("@hash", from.Hash), ("@id", clash.Id));
				Exec("DELETE FROM artwork WHERE id = @id", ("@id", from.Id));
			} else {
				Exec("UPDATE artwork SET uri = @uri WHERE id = @id", ("@uri", newUri), ("@id", from.Id));
			}
		}
	}

	/**
	 * @brief Deletes an artwork record; its assets keep existing but lose the link
	 * @param uri  Source path
	 */
	public static void DeleteArtwork(string uri) {
		lock (s_lock) {
			if (s_db is null) return;
			Exec("DELETE FROM artwork WHERE uri = @uri", ("@uri", uri));
		}
	}

	/**
	 * @brief Clears the artwork link and output info of assets, then drops artwork rows nothing points at
	 * @param uids  Asset UIDs
	 */
	public static void UnlinkArtwork(IEnumerable<string> uids) {
		lock (s_lock) {
			if (s_db is null) return;
			foreach (var uid in uids)
				Exec("UPDATE assets SET artwork_id = NULL, output_name = NULL, output_hash = NULL WHERE uid = @uid", ("@uid", uid));
			Exec("DELETE FROM artwork WHERE id NOT IN (SELECT artwork_id FROM assets WHERE artwork_id IS NOT NULL)");
		}
	}

	/**
	 * @brief UpsertArtwork() without the lock
	 * @param uri  Source path
	 * @return Row id
	 */
	private static string UpsertArtworkRow(string uri) {
		var existing = Query(ArtworkSelect + " WHERE uri = @uri", ReadArtwork, ("@uri", uri)).FirstOrDefault();
		if (existing is not null) return existing.Id;
		var id = UidGenerator.Generate();
		Exec("INSERT INTO artwork (id, uri, hash) VALUES (@id, @uri, NULL)", ("@id", id), ("@uri", uri));
		return id;
	}

	/**
	 * @brief Writes the shipped asset database (`game.db`) for a packed build
	 *
	 * Tables: `assets(uid, type, db, path)` for every asset in a packed
	 * database (`.d.lua` stubs left out), `paks(db, file, size, hash)` with
	 * the size and SHA-256 of each pak if it exists yet, and
	 * `extensions(id, dependencies)`.
	 *
	 * @param path        Output file; any existing file and its WAL/SHM/journal are deleted first
	 * @param paks        (database, pak file relative to @p path's folder)
	 * @param extensions  (extension id, dependencies string), or null
	 * @see tools_packer
	 */
	public static void ExportRuntimeDatabase(string path, IReadOnlyList<(string Db, string File)> paks, IReadOnlyList<(string Id, string Dependencies)>? extensions = null) {
		// Start from a clean file.
		var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
		Directory.CreateDirectory(folder);
		foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
			if (File.Exists(path + suffix))
				File.Delete(path + suffix);

		var packed = paks.Select(p => p.Db).ToHashSet(StringComparer.Ordinal);
		var rows = ListAll().Where(a => packed.Contains(a.Db) && !a.Path.EndsWith(".d.lua", StringComparison.OrdinalIgnoreCase)).ToList();

		using (var db = new SqliteConnection($"Data Source={path};Pooling=False")) {
			db.Open();
			using var tx = db.BeginTransaction();

			void Run(string sql, params (string Name, object? Value)[] args) {
				using var cmd = db.CreateCommand();
				cmd.Transaction = tx;
				cmd.CommandText = sql;
				foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
				cmd.ExecuteNonQuery();
			}

			// Schema, extensions, assets, then one row per pak with size and hash.
			Run("CREATE TABLE assets (uid TEXT PRIMARY KEY, type TEXT NOT NULL, db TEXT NOT NULL, path TEXT NOT NULL)");
			Run("CREATE TABLE paks (db TEXT PRIMARY KEY, file TEXT NOT NULL, size INTEGER, hash TEXT)");
			Run("CREATE TABLE extensions (id TEXT PRIMARY KEY, dependencies TEXT NOT NULL)");
			foreach (var (id, dependencies) in extensions ?? [])
				Run("INSERT INTO extensions (id, dependencies) VALUES (@id, @dependencies)", ("@id", id), ("@dependencies", dependencies));
			foreach (var row in rows)
				Run("INSERT INTO assets (uid, type, db, path) VALUES (@uid, @type, @db, @path)",
					("@uid", row.Uid), ("@type", row.Type), ("@db", row.Db), ("@path", row.Path));

			foreach (var (name, file) in paks) {
				var pakPath = Path.Combine(folder, file);
				long? size = null;
				string? hash = null;
				if (File.Exists(pakPath)) {
					size = new FileInfo(pakPath).Length;
					using var stream = File.OpenRead(pakPath);
					hash = Convert.ToHexString(SHA256.HashData(stream));
				}

				Run("INSERT INTO paks (db, file, size, hash) VALUES (@db, @file, @size, @hash)",
					("@db", name), ("@file", file.Replace('\\', '/')), ("@size", size), ("@hash", hash));
			}

			tx.Commit();
		}

		SqliteConnection.ClearAllPools();
	}

	private const string AssetSelect =
		"SELECT uid, type, db, path, artwork_id, output_name, output_hash, created_at, modified_at FROM assets";

	private const string ArtworkSelect = "SELECT id, uri, hash FROM artwork";

	/**
	 * @brief Maps an #AssetSelect row
	 * @param r  Reader
	 * @return Record
	 */
	private static AssetRecord ReadAsset(SqliteDataReader r) {
		return new AssetRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
			NullableString(r, 4), NullableString(r, 5), NullableString(r, 6), r.GetString(7), NullableString(r, 8));
	}

	/**
	 * @brief Maps an #ArtworkSelect row
	 * @param r  Reader
	 * @return Record
	 */
	private static ArtworkRecord ReadArtwork(SqliteDataReader r) {
		return new ArtworkRecord(r.GetString(0), r.GetString(1), NullableString(r, 2));
	}

	/**
	 * @brief Column as string or null
	 * @param r      Reader
	 * @param index  Column
	 * @return Value
	 */
	private static string? NullableString(SqliteDataReader r, int index) {
		return r.IsDBNull(index) ? null : r.GetString(index);
	}

	/**
	 * @brief Splits `db://path` (backslashes become `/`)
	 * @param virtualPath  Virtual path
	 * @param db           Receives the scheme without `://`
	 * @param path         Receives the rest
	 * @return False when there's no scheme
	 */
	public static bool TrySplit(string virtualPath, out string db, out string path) {
		db = path = "";
		var sep = virtualPath.IndexOf("://", StringComparison.Ordinal);
		if (sep <= 0) return false;
		db = virtualPath[..sep];
		path = virtualPath[(sep + 3)..].Replace('\\', '/');
		return true;
	}

	/**
	 * @brief Whether a scheme's assets go in the cache: `core` and the project databases
	 * @param db  Scheme
	 * @return Tracked
	 */
	public static bool IsTrackedScheme(string db) {
		return db == CoreDb || ProjectContext.Databases.Contains(db);
	}

	/**
	 * @brief Escapes `\`, `%` and `_` for a LIKE with `ESCAPE '\'`
	 * @param text  Text
	 * @return Escaped text
	 */
	private static string EscapeLike(string text) {
		return text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
	}

	/**
	 * @brief Builds a command on the open connection; null values become DBNull, caller holds the lock
	 * @param sql   SQL
	 * @param args  (name, value) pairs
	 * @return Command to dispose
	 */
	private static SqliteCommand Command(string sql, (string Name, object? Value)[] args) {
		var cmd = s_db!.CreateCommand();
		cmd.CommandText = sql;
		foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
		return cmd;
	}

	/**
	 * @brief Runs a statement
	 * @param sql   SQL
	 * @param args  Parameters
	 * @return Rows affected
	 */
	private static int Exec(string sql, params (string Name, object? Value)[] args) {
		using var cmd = Command(sql, args);
		return cmd.ExecuteNonQuery();
	}

	/**
	 * @brief Runs a query for one value
	 * @tparam T    Result type
	 * @param sql   SQL
	 * @param args  Parameters
	 * @return Value, or default for no row or NULL
	 */
	private static T? Scalar<T>(string sql, params (string Name, object? Value)[] args) {
		using var cmd = Command(sql, args);
		var value = cmd.ExecuteScalar();
		return value is null or DBNull ? default : (T)Convert.ChangeType(value, typeof(T));
	}

	/**
	 * @brief Runs a query and maps each row
	 * @tparam T    Row type
	 * @param sql   SQL
	 * @param map   Row mapper
	 * @param args  Parameters
	 * @return Rows
	 */
	private static List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args) {
		using var cmd = Command(sql, args);
		using var reader = cmd.ExecuteReader();
		var rows = new List<T>();
		while (reader.Read()) rows.Add(map(reader));
		return rows;
	}
}
