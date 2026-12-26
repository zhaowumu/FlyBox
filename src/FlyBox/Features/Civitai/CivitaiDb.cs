using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FlyBox;

internal sealed record CivitaiImageRecord(
    string Id,
    string Creator,
    string Url,
    string NsfwLevel,
    string MediaType,
    string CreatedAt,
    string? Prompt = null);

internal sealed record DbCreatorSummary(int FileCount, int TotalCount, int IgnoredCount, string? LastSyncAt);

internal sealed class CivitaiDb
{
    static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".mp4", ".gif" };
    static readonly HashSet<string> ImageOnlyExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp" };

    readonly string dbPath;
    readonly string dataFolder;
    readonly string dataFolderPrefix;
    readonly string connString;

    public string Path => dbPath;

    public CivitaiDb(string dataFolder)
    {
        this.dataFolder = System.IO.Path.GetFullPath(dataFolder).TrimEnd('\\', '/');
        dataFolderPrefix = this.dataFolder + System.IO.Path.DirectorySeparatorChar;
        Directory.CreateDirectory(this.dataFolder);
        dbPath = System.IO.Path.Combine(this.dataFolder, "flybox.db");
        connString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        Initialize();
    }

    string ToRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        if (!System.IO.Path.IsPathRooted(path))
            return path.Replace('/', '\\').TrimStart('\\');
        string full = System.IO.Path.GetFullPath(path);
        if (full.StartsWith(dataFolderPrefix, StringComparison.OrdinalIgnoreCase))
            return full[dataFolderPrefix.Length..].Replace('/', '\\');
        return path;
    }

    string ToFullPath(string storedPath, string? creator = null)
    {
        if (string.IsNullOrWhiteSpace(storedPath)) return "";
        if (!System.IO.Path.IsPathRooted(storedPath))
            return System.IO.Path.Combine(dataFolder, storedPath);
        if (File.Exists(storedPath)) return storedPath;
        if (!string.IsNullOrWhiteSpace(creator))
        {
            string marker = "\\" + creator + "\\";
            int idx = storedPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string candidate = System.IO.Path.Combine(dataFolder, storedPath[(idx + 1)..]);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return storedPath;
    }

    SqliteConnection Open()
    {
        var conn = new SqliteConnection(connString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    void Initialize()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS creators (
                username TEXT PRIMARY KEY COLLATE NOCASE,
                civitai_id INTEGER DEFAULT 0,
                is_following INTEGER DEFAULT 0,
                is_starred INTEGER DEFAULT 0,
                sync_cursor TEXT,
                last_sync_at TEXT,
                note TEXT DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS media (
                id TEXT PRIMARY KEY,
                creator TEXT NOT NULL COLLATE NOCASE,
                url TEXT DEFAULT '',
                local_path TEXT,
                nsfw_level TEXT DEFAULT 'Normal',
                media_type TEXT DEFAULT 'image',
                created_at TEXT DEFAULT '',
                rating INTEGER DEFAULT 0,
                ignored INTEGER DEFAULT 0,
                prompt TEXT,
                extra_json TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_media_creator ON media(creator);
            CREATE INDEX IF NOT EXISTS idx_media_rating ON media(rating);
            CREATE INDEX IF NOT EXISTS idx_media_ignored ON media(ignored);
            CREATE INDEX IF NOT EXISTS idx_media_local ON media(local_path);

            CREATE TABLE IF NOT EXISTS tags (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL UNIQUE COLLATE NOCASE
            );

            CREATE TABLE IF NOT EXISTS media_tags (
                media_id TEXT NOT NULL,
                tag_id INTEGER NOT NULL,
                PRIMARY KEY (media_id, tag_id)
            );

            CREATE TABLE IF NOT EXISTS characters (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                nickname TEXT DEFAULT '主人',
                persona TEXT DEFAULT '温柔',
                bio TEXT DEFAULT '',
                avatar_path TEXT DEFAULT '',
                is_pet INTEGER DEFAULT 0,
                stats_json TEXT DEFAULT '{}',
                profile_md_path TEXT DEFAULT '',
                updated_at TEXT DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS character_gallery (
                character_id TEXT NOT NULL,
                media_id TEXT NOT NULL,
                mood_tag TEXT DEFAULT '',
                sort_order INTEGER DEFAULT 0,
                PRIMARY KEY (character_id, media_id)
            );

            CREATE TABLE IF NOT EXISTS character_logs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                character_id TEXT NOT NULL,
                action TEXT NOT NULL,
                summary TEXT DEFAULT '',
                delta_json TEXT DEFAULT '{}',
                created_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        using var verCmd = conn.CreateCommand();
        verCmd.CommandText = "PRAGMA user_version;";
        int version = Convert.ToInt32(verCmd.ExecuteScalar());
        if (version < 2)
        {
            MigratePathsToRelative(conn);
            using var setVer = conn.CreateCommand();
            setVer.CommandText = "PRAGMA user_version = 2;";
            setVer.ExecuteNonQuery();
        }
    }

    void MigratePathsToRelative(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();

        // 1. 快速批量剥离当前图库目录前缀
        using (var bulk = conn.CreateCommand())
        {
            bulk.Transaction = tx;
            bulk.CommandText = """
                UPDATE media
                SET local_path = REPLACE(SUBSTR(local_path, $len + 1), '/', '\')
                WHERE local_path IS NOT NULL
                  AND LOWER(SUBSTR(local_path, 1, $len)) = LOWER($prefix);
                """;
            bulk.Parameters.AddWithValue("$len", dataFolderPrefix.Length);
            bulk.Parameters.AddWithValue("$prefix", dataFolderPrefix);
            bulk.ExecuteNonQuery();
        }

        // 2. 兜底处理已搬迁目录遗留的旧盘符/旧根目录绝对路径（按 \creator\ 截取相对路径）
        List<(string Id, string RelPath)> remapped = [];
        using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = """
                SELECT id, creator, local_path FROM media
                WHERE local_path IS NOT NULL AND (local_path LIKE '_:\%' OR local_path LIKE '_:/%' OR local_path LIKE '\\%');
                """;
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                string id = reader.GetString(0);
                string creator = reader.GetString(1);
                string oldPath = reader.GetString(2).Replace('/', '\\');
                string marker = "\\" + creator + "\\";
                int idx = oldPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                    remapped.Add((id, oldPath[(idx + 1)..]));
            }
        }

        if (remapped.Count > 0)
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE media SET local_path = $p WHERE id = $id;";
            var pPath = upd.Parameters.Add("$p", SqliteType.Text);
            var pId = upd.Parameters.Add("$id", SqliteType.Text);
            foreach (var (id, rel) in remapped)
            {
                pPath.Value = rel;
                pId.Value = id;
                upd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    public bool IsEmpty()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM media;";
        return Convert.ToInt64(cmd.ExecuteScalar()) == 0;
    }

    public (int Creators, int Records, int Files) ImportLegacyFolder()
    {
        if (!Directory.Exists(dataFolder)) return (0, 0, 0);
        int creatorCount = 0, recordCount = 0, fileCount = 0;

        using var conn = Open();
        using var tx = conn.BeginTransaction();

        using var upsertCreator = conn.CreateCommand();
        upsertCreator.Transaction = tx;
        upsertCreator.CommandText = """
            INSERT INTO creators (username, sync_cursor) VALUES ($u, $c)
            ON CONFLICT(username) DO UPDATE SET sync_cursor = COALESCE(excluded.sync_cursor, creators.sync_cursor);
            """;
        var pCu = upsertCreator.Parameters.Add("$u", SqliteType.Text);
        var pCc = upsertCreator.Parameters.Add("$c", SqliteType.Text);

        using var upsertMedia = conn.CreateCommand();
        upsertMedia.Transaction = tx;
        upsertMedia.CommandText = """
            INSERT INTO media (id, creator, url, local_path, nsfw_level, media_type, created_at)
            VALUES ($id, $creator, $url, $path, $nsfw, $type, $created)
            ON CONFLICT(id) DO UPDATE SET
                url = CASE WHEN excluded.url <> '' THEN excluded.url ELSE media.url END,
                local_path = COALESCE(excluded.local_path, media.local_path),
                nsfw_level = CASE WHEN excluded.nsfw_level <> '' THEN excluded.nsfw_level ELSE media.nsfw_level END;
            """;
        var pId = upsertMedia.Parameters.Add("$id", SqliteType.Text);
        var pCreator = upsertMedia.Parameters.Add("$creator", SqliteType.Text);
        var pUrl = upsertMedia.Parameters.Add("$url", SqliteType.Text);
        var pPath = upsertMedia.Parameters.Add("$path", SqliteType.Text);
        var pNsfw = upsertMedia.Parameters.Add("$nsfw", SqliteType.Text);
        var pType = upsertMedia.Parameters.Add("$type", SqliteType.Text);
        var pCreated = upsertMedia.Parameters.Add("$created", SqliteType.Text);

        foreach (var dir in Directory.EnumerateDirectories(dataFolder))
        {
            string username = System.IO.Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(username) || username.StartsWith('.')) continue;
            creatorCount++;

            string cursorPath = System.IO.Path.Combine(dir, "cursor.txt");
            string? cursor = File.Exists(cursorPath) ? File.ReadAllText(cursorPath).Trim() : null;
            if (string.IsNullOrEmpty(cursor)) cursor = null;
            pCu.Value = username;
            pCc.Value = (object?)cursor ?? DBNull.Value;
            upsertCreator.ExecuteNonQuery();

            // 1. 扫描本地实际文件，按文件名(id)建立映射
            Dictionary<string, (string Path, string Nsfw, string Type)> localMap = new(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    string ext = System.IO.Path.GetExtension(file);
                    if (!MediaExts.Contains(ext)) continue;
                    string id = System.IO.Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    string parent = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(file)!) ?? "Normal";
                    if (parent.Equals(username, StringComparison.OrdinalIgnoreCase)) parent = "Normal";
                    string mtype = ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ? "video" : "image";
                    localMap[id] = (ToRelativePath(file), parent, mtype);
                    fileCount++;
                }
            }
            catch { }

            // 2. 读取旧版 data.json
            HashSet<string> importedIds = new(StringComparer.OrdinalIgnoreCase);
            string jsonPath = System.IO.Path.Combine(dir, "data.json");
            if (File.Exists(jsonPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
                    if (doc.RootElement.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in imgs.EnumerateArray())
                        {
                            string id = item.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                            if (string.IsNullOrWhiteSpace(id)) continue;
                            string url = item.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                            string nsfw = item.TryGetProperty("nsfwLevel", out var nEl) ? nEl.ToString() : "Normal";
                            string type = item.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "image" : "image";
                            string created = item.TryGetProperty("createdAt", out var cEl) ? cEl.GetString() ?? "" : "";
                            localMap.TryGetValue(id, out var found);

                            pId.Value = id;
                            pCreator.Value = username;
                            pUrl.Value = url;
                            pPath.Value = (object?)found.Path ?? DBNull.Value;
                            pNsfw.Value = string.IsNullOrWhiteSpace(nsfw) ? "Normal" : nsfw;
                            pType.Value = string.IsNullOrWhiteSpace(type) ? "image" : type;
                            pCreated.Value = created;
                            upsertMedia.ExecuteNonQuery();
                            importedIds.Add(id);
                            recordCount++;
                        }
                    }
                }
                catch { }
            }

            // 3. 本地存在但不在 data.json 中的孤立媒体文件也补录
            foreach (var (id, info) in localMap)
            {
                if (importedIds.Contains(id)) continue;
                pId.Value = id;
                pCreator.Value = username;
                pUrl.Value = "";
                pPath.Value = info.Path;
                pNsfw.Value = info.Nsfw;
                pType.Value = info.Type;
                pCreated.Value = "";
                upsertMedia.ExecuteNonQuery();
                recordCount++;
            }
        }

        tx.Commit();
        return (creatorCount, recordCount, fileCount);
    }

    public void UpsertFollowing(IEnumerable<CivitaiCreator> creators)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var reset = conn.CreateCommand();
        reset.Transaction = tx;
        reset.CommandText = "UPDATE creators SET is_following = 0;";
        reset.ExecuteNonQuery();

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO creators (username, civitai_id, is_following)
            VALUES ($u, $id, 1)
            ON CONFLICT(username) DO UPDATE SET civitai_id = excluded.civitai_id, is_following = 1;
            """;
        var pu = cmd.Parameters.Add("$u", SqliteType.Text);
        var pid = cmd.Parameters.Add("$id", SqliteType.Integer);
        foreach (var c in creators)
        {
            pu.Value = c.Username;
            pid.Value = c.Id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public Dictionary<string, DbCreatorSummary> GetCreatorSummaries()
    {
        Dictionary<string, DbCreatorSummary> map = new(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.creator,
                   SUM(CASE WHEN m.local_path IS NOT NULL AND m.local_path <> '' AND m.ignored = 0 THEN 1 ELSE 0 END) AS files,
                   COUNT(1) AS total,
                   SUM(CASE WHEN m.ignored = 1 THEN 1 ELSE 0 END) AS ignored,
                   c.last_sync_at
            FROM media m
            LEFT JOIN creators c ON c.username = m.creator
            GROUP BY m.creator;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string creator = reader.GetString(0);
            int files = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
            int total = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
            int ignored = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
            string? syncAt = reader.IsDBNull(4) ? null : reader.GetString(4);
            map[creator] = new(files, total, ignored, syncAt);
        }
        return map;
    }

    public HashSet<string> GetCreatorKnownIds(string creator)
    {
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM media WHERE creator = $c;";
        cmd.Parameters.AddWithValue("$c", creator);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    public List<CivitaiImageRecord> GetPendingDownloads(string creator)
    {
        List<CivitaiImageRecord> list = [];
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, creator, url, nsfw_level, media_type, created_at, prompt
            FROM media
            WHERE creator = $c
              AND ignored = 0
              AND url IS NOT NULL AND url <> ''
              AND (local_path IS NULL OR local_path = '');
            """;
        cmd.Parameters.AddWithValue("$c", creator);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? "Normal" : reader.GetString(3),
                reader.IsDBNull(4) ? "image" : reader.GetString(4),
                reader.IsDBNull(5) ? "" : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return list;
    }

    public int UpsertMediaBatch(string creator, IEnumerable<CivitaiImageRecord> items)
    {
        int inserted = 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        using var ensure = conn.CreateCommand();
        ensure.Transaction = tx;
        ensure.CommandText = "INSERT OR IGNORE INTO creators (username) VALUES ($u);";
        ensure.Parameters.AddWithValue("$u", creator);
        ensure.ExecuteNonQuery();

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO media (id, creator, url, nsfw_level, media_type, created_at, prompt)
            VALUES ($id, $creator, $url, $nsfw, $type, $created, $prompt)
            ON CONFLICT(id) DO UPDATE SET
                url = CASE WHEN excluded.url <> '' THEN excluded.url ELSE media.url END,
                nsfw_level = CASE WHEN excluded.nsfw_level <> '' THEN excluded.nsfw_level ELSE media.nsfw_level END,
                prompt = COALESCE(excluded.prompt, media.prompt);
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pCreator = cmd.Parameters.Add("$creator", SqliteType.Text);
        var pUrl = cmd.Parameters.Add("$url", SqliteType.Text);
        var pNsfw = cmd.Parameters.Add("$nsfw", SqliteType.Text);
        var pType = cmd.Parameters.Add("$type", SqliteType.Text);
        var pCreated = cmd.Parameters.Add("$created", SqliteType.Text);
        var pPrompt = cmd.Parameters.Add("$prompt", SqliteType.Text);

        foreach (var item in items)
        {
            pId.Value = item.Id;
            pCreator.Value = creator;
            pUrl.Value = item.Url;
            pNsfw.Value = string.IsNullOrWhiteSpace(item.NsfwLevel) ? "Normal" : item.NsfwLevel;
            pType.Value = string.IsNullOrWhiteSpace(item.MediaType) ? "image" : item.MediaType;
            pCreated.Value = item.CreatedAt;
            pPrompt.Value = (object?)item.Prompt ?? DBNull.Value;
            inserted += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return inserted;
    }

    public void MarkDownloaded(string id, string localPath)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media SET local_path = $p WHERE id = $id;";
        cmd.Parameters.AddWithValue("$p", ToRelativePath(localPath));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void MarkIgnoredByPath(string localPath)
    {
        string id = System.IO.Path.GetFileNameWithoutExtension(localPath);
        string rel = ToRelativePath(localPath);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media SET ignored = 1, local_path = NULL WHERE local_path = $rel OR local_path = $p OR id = $id;";
        cmd.Parameters.AddWithValue("$rel", rel);
        cmd.Parameters.AddWithValue("$p", localPath);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public string? GetSyncCursor(string creator)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sync_cursor FROM creators WHERE username = $u;";
        cmd.Parameters.AddWithValue("$u", creator);
        var val = cmd.ExecuteScalar() as string;
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    public void SetSyncState(string creator, string? cursor, bool updateTimestamp)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = updateTimestamp
            ? """
              INSERT INTO creators (username, sync_cursor, last_sync_at) VALUES ($u, $c, $t)
              ON CONFLICT(username) DO UPDATE SET sync_cursor = excluded.sync_cursor, last_sync_at = excluded.last_sync_at;
              """
            : """
              INSERT INTO creators (username, sync_cursor) VALUES ($u, $c)
              ON CONFLICT(username) DO UPDATE SET sync_cursor = excluded.sync_cursor;
              """;
        cmd.Parameters.AddWithValue("$u", creator);
        cmd.Parameters.AddWithValue("$c", (object?)cursor ?? DBNull.Value);
        if (updateTimestamp) cmd.Parameters.AddWithValue("$t", DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        cmd.ExecuteNonQuery();
    }

    public List<(string Path, string Creator)> GetRandomImagePool()
    {
        List<(string, string)> list = [];
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT local_path, creator FROM media WHERE ignored = 0 AND local_path IS NOT NULL AND local_path <> '';";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string creator = reader.GetString(1);
            string p = ToFullPath(reader.GetString(0), creator);
            if (ImageOnlyExts.Contains(System.IO.Path.GetExtension(p)))
                list.Add((p, creator));
        }
        return list;
    }

    public Dictionary<string, List<string>> GetCreatorPreviewPaths(int maxPerCreator = 4)
    {
        Dictionary<string, List<string>> map = new(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT creator, local_path FROM (
                SELECT creator, local_path,
                       ROW_NUMBER() OVER (PARTITION BY creator ORDER BY created_at DESC, id DESC) AS rn
                FROM media
                WHERE ignored = 0
                  AND local_path IS NOT NULL AND local_path <> ''
                  AND (media_type IS NULL OR media_type <> 'video')
            )
            WHERE rn <= $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", maxPerCreator + 4);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string creator = reader.GetString(0);
            string path = ToFullPath(reader.GetString(1), creator);
            if (!ImageOnlyExts.Contains(System.IO.Path.GetExtension(path))) continue;
            if (!map.TryGetValue(creator, out var list))
            {
                list = [];
                map[creator] = list;
            }
            if (list.Count < maxPerCreator && File.Exists(path))
                list.Add(path);
        }
        return map;
    }
}
