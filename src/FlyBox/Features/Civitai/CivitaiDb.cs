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
    string? Prompt = null,
    long PostId = 0,
    int BrowsingLevel = 0,
    int Width = 0,
    int Height = 0,
    string BaseModel = "");

internal sealed record DbCreatorSummary(int FileCount, int TotalCount, int IgnoredCount, string? LastSyncAt);
internal sealed record MediaTagEntry(string Name, string Source, double Confidence);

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

    internal static int InferBrowsingLevel(string? nsfwLevel) => (nsfwLevel ?? "").Trim().ToLowerInvariant() switch
    {
        "none" or "normal" or "pg" => 1,
        "soft" or "pg13" or "pg-13" => 2,
        "mature" or "r" => 4,
        "x" => 8,
        "xxx" => 16,
        _ => 1
    };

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
                rating INTEGER DEFAULT 0,
                sync_cursor TEXT,
                last_sync_at TEXT,
                note TEXT DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS media (
                id TEXT PRIMARY KEY,
                creator TEXT NOT NULL COLLATE NOCASE,
                post_id INTEGER DEFAULT 0,
                url TEXT DEFAULT '',
                local_path TEXT,
                nsfw_level TEXT DEFAULT 'Normal',
                browsing_level INTEGER DEFAULT 0,
                media_type TEXT DEFAULT 'image',
                width INTEGER DEFAULT 0,
                height INTEGER DEFAULT 0,
                base_model TEXT DEFAULT '',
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
                source TEXT DEFAULT 'user',
                confidence REAL DEFAULT 1.0,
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

        int version = GetUserVersion(conn);
        if (version < 2)
        {
            MigratePathsToRelative(conn);
            SetUserVersion(conn, 2);
            version = 2;
        }
        if (version < 3)
        {
            MigrateSchemaV3(conn);
            SetUserVersion(conn, 3);
            version = 3;
        }
        if (version < 4)
        {
            MigrateSchemaV4(conn);
            SetUserVersion(conn, 4);
        }
    }

    static int GetUserVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    static void SetUserVersion(SqliteConnection conn, int version)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA user_version = {version};";
        cmd.ExecuteNonQuery();
    }

    static HashSet<string> GetTableColumns(SqliteConnection conn, string table)
    {
        HashSet<string> cols = new(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) cols.Add(reader.GetString(1));
        return cols;
    }

    static void EnsureColumn(SqliteConnection conn, HashSet<string> existing, string table, string column, string definition)
    {
        if (existing.Contains(column)) return;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        cmd.ExecuteNonQuery();
        existing.Add(column);
    }

    static void MigrateSchemaV3(SqliteConnection conn)
    {
        var mediaCols = GetTableColumns(conn, "media");
        EnsureColumn(conn, mediaCols, "media", "post_id", "INTEGER DEFAULT 0");
        EnsureColumn(conn, mediaCols, "media", "browsing_level", "INTEGER DEFAULT 0");
        EnsureColumn(conn, mediaCols, "media", "width", "INTEGER DEFAULT 0");
        EnsureColumn(conn, mediaCols, "media", "height", "INTEGER DEFAULT 0");
        EnsureColumn(conn, mediaCols, "media", "base_model", "TEXT DEFAULT ''");

        var tagCols = GetTableColumns(conn, "media_tags");
        EnsureColumn(conn, tagCols, "media_tags", "source", "TEXT DEFAULT 'user'");
        EnsureColumn(conn, tagCols, "media_tags", "confidence", "REAL DEFAULT 1.0");

        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE INDEX IF NOT EXISTS idx_media_post ON media(post_id);
            CREATE INDEX IF NOT EXISTS idx_media_browsing ON media(browsing_level);
            CREATE INDEX IF NOT EXISTS idx_media_base_model ON media(base_model);
            CREATE INDEX IF NOT EXISTS idx_media_tags_tag ON media_tags(tag_id);

            UPDATE media
            SET browsing_level = CASE LOWER(COALESCE(nsfw_level, ''))
                WHEN 'none'   THEN 1
                WHEN 'normal' THEN 1
                WHEN 'soft'   THEN 2
                WHEN 'mature' THEN 4
                WHEN 'x'      THEN 8
                WHEN 'xxx'    THEN 16
                ELSE 1
            END
            WHERE browsing_level IS NULL OR browsing_level = 0;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    static void MigrateSchemaV4(SqliteConnection conn)
    {
        var creatorCols = GetTableColumns(conn, "creators");
        EnsureColumn(conn, creatorCols, "creators", "rating", "INTEGER DEFAULT 0");

        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE creators SET rating = 5 WHERE (rating IS NULL OR rating = 0) AND is_starred > 0;
            CREATE INDEX IF NOT EXISTS idx_creators_rating ON creators(rating);
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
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
            INSERT INTO media (id, creator, post_id, url, local_path, nsfw_level, browsing_level, media_type, width, height, base_model, created_at)
            VALUES ($id, $creator, $postId, $url, $path, $nsfw, $browsing, $type, $w, $h, $baseModel, $created)
            ON CONFLICT(id) DO UPDATE SET
                post_id = CASE WHEN excluded.post_id > 0 THEN excluded.post_id ELSE media.post_id END,
                url = CASE WHEN excluded.url <> '' THEN excluded.url ELSE media.url END,
                local_path = COALESCE(excluded.local_path, media.local_path),
                nsfw_level = CASE WHEN excluded.nsfw_level <> '' THEN excluded.nsfw_level ELSE media.nsfw_level END,
                browsing_level = CASE WHEN excluded.browsing_level > 0 THEN excluded.browsing_level ELSE media.browsing_level END,
                width = CASE WHEN excluded.width > 0 THEN excluded.width ELSE media.width END,
                height = CASE WHEN excluded.height > 0 THEN excluded.height ELSE media.height END,
                base_model = CASE WHEN excluded.base_model <> '' THEN excluded.base_model ELSE media.base_model END;
            """;
        var pId = upsertMedia.Parameters.Add("$id", SqliteType.Text);
        var pCreator = upsertMedia.Parameters.Add("$creator", SqliteType.Text);
        var pPostId = upsertMedia.Parameters.Add("$postId", SqliteType.Integer);
        var pUrl = upsertMedia.Parameters.Add("$url", SqliteType.Text);
        var pPath = upsertMedia.Parameters.Add("$path", SqliteType.Text);
        var pNsfw = upsertMedia.Parameters.Add("$nsfw", SqliteType.Text);
        var pBrowsing = upsertMedia.Parameters.Add("$browsing", SqliteType.Integer);
        var pType = upsertMedia.Parameters.Add("$type", SqliteType.Text);
        var pW = upsertMedia.Parameters.Add("$w", SqliteType.Integer);
        var pH = upsertMedia.Parameters.Add("$h", SqliteType.Integer);
        var pBaseModel = upsertMedia.Parameters.Add("$baseModel", SqliteType.Text);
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
                            int browsing = item.TryGetProperty("browsingLevel", out var bEl) && bEl.TryGetInt32(out int bv) ? bv : InferBrowsingLevel(nsfw);
                            long postId = item.TryGetProperty("postId", out var pidEl) && pidEl.TryGetInt64(out long pv) ? pv : 0;
                            int w = item.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out int wv) ? wv : 0;
                            int h = item.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out int hv) ? hv : 0;
                            string baseModel = item.TryGetProperty("baseModel", out var bmEl) && bmEl.ValueKind == JsonValueKind.String ? bmEl.GetString() ?? "" : "";
                            string type = item.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "image" : "image";
                            string created = item.TryGetProperty("createdAt", out var cEl) ? cEl.GetString() ?? "" : "";
                            localMap.TryGetValue(id, out var found);

                            pId.Value = id;
                            pCreator.Value = username;
                            pPostId.Value = postId;
                            pUrl.Value = url;
                            pPath.Value = (object?)found.Path ?? DBNull.Value;
                            pNsfw.Value = string.IsNullOrWhiteSpace(nsfw) ? "Normal" : nsfw;
                            pBrowsing.Value = browsing;
                            pType.Value = string.IsNullOrWhiteSpace(type) ? "image" : type;
                            pW.Value = w;
                            pH.Value = h;
                            pBaseModel.Value = baseModel;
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
                pPostId.Value = 0;
                pUrl.Value = "";
                pPath.Value = info.Path;
                pNsfw.Value = info.Nsfw;
                pBrowsing.Value = InferBrowsingLevel(info.Nsfw);
                pType.Value = info.Type;
                pW.Value = 0;
                pH.Value = 0;
                pBaseModel.Value = "";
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

    public Dictionary<string, int> GetCreatorRatings()
    {
        Dictionary<string, int> map = new(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT username, rating FROM creators WHERE rating > 0;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            map[reader.GetString(0)] = reader.GetInt32(1);
        return map;
    }

    public void SetCreatorRating(string username, int rating)
    {
        rating = Math.Clamp(rating, 0, 5);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO creators (username, rating, is_starred) VALUES ($u, $r, $s)
            ON CONFLICT(username) DO UPDATE SET rating = excluded.rating, is_starred = excluded.is_starred;
            """;
        cmd.Parameters.AddWithValue("$u", username);
        cmd.Parameters.AddWithValue("$r", rating);
        cmd.Parameters.AddWithValue("$s", rating > 0 ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public void MarkUnfollowed(string username)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE creators SET is_following = 0 WHERE username = $u;";
        cmd.Parameters.AddWithValue("$u", username);
        cmd.ExecuteNonQuery();
    }

    public List<string> GetAutoSyncCreators(int minRating)
    {
        List<string> list = [];
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT username FROM creators
            WHERE rating >= $min AND (is_following = 1 OR civitai_id = 0)
            ORDER BY rating DESC, username ASC;
            """;
        cmd.Parameters.AddWithValue("$min", Math.Clamp(minRating, 1, 5));
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list;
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
            SELECT id, creator, url, nsfw_level, media_type, created_at, prompt, post_id, browsing_level, width, height, base_model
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
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? 0 : reader.GetInt64(7),
                reader.IsDBNull(8) ? 0 : reader.GetInt32(8),
                reader.IsDBNull(9) ? 0 : reader.GetInt32(9),
                reader.IsDBNull(10) ? 0 : reader.GetInt32(10),
                reader.IsDBNull(11) ? "" : reader.GetString(11)));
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
            INSERT INTO media (id, creator, post_id, url, nsfw_level, browsing_level, media_type, width, height, base_model, created_at, prompt)
            VALUES ($id, $creator, $postId, $url, $nsfw, $browsing, $type, $w, $h, $baseModel, $created, $prompt)
            ON CONFLICT(id) DO UPDATE SET
                post_id = CASE WHEN excluded.post_id > 0 THEN excluded.post_id ELSE media.post_id END,
                url = CASE WHEN excluded.url <> '' THEN excluded.url ELSE media.url END,
                nsfw_level = CASE WHEN excluded.nsfw_level <> '' THEN excluded.nsfw_level ELSE media.nsfw_level END,
                browsing_level = CASE WHEN excluded.browsing_level > 0 THEN excluded.browsing_level ELSE media.browsing_level END,
                width = CASE WHEN excluded.width > 0 THEN excluded.width ELSE media.width END,
                height = CASE WHEN excluded.height > 0 THEN excluded.height ELSE media.height END,
                base_model = CASE WHEN excluded.base_model <> '' THEN excluded.base_model ELSE media.base_model END,
                prompt = COALESCE(excluded.prompt, media.prompt);
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pCreator = cmd.Parameters.Add("$creator", SqliteType.Text);
        var pPostId = cmd.Parameters.Add("$postId", SqliteType.Integer);
        var pUrl = cmd.Parameters.Add("$url", SqliteType.Text);
        var pNsfw = cmd.Parameters.Add("$nsfw", SqliteType.Text);
        var pBrowsing = cmd.Parameters.Add("$browsing", SqliteType.Integer);
        var pType = cmd.Parameters.Add("$type", SqliteType.Text);
        var pW = cmd.Parameters.Add("$w", SqliteType.Integer);
        var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
        var pBaseModel = cmd.Parameters.Add("$baseModel", SqliteType.Text);
        var pCreated = cmd.Parameters.Add("$created", SqliteType.Text);
        var pPrompt = cmd.Parameters.Add("$prompt", SqliteType.Text);

        foreach (var item in items)
        {
            string nsfw = string.IsNullOrWhiteSpace(item.NsfwLevel) ? "Normal" : item.NsfwLevel;
            pId.Value = item.Id;
            pCreator.Value = creator;
            pPostId.Value = item.PostId;
            pUrl.Value = item.Url;
            pNsfw.Value = nsfw;
            pBrowsing.Value = item.BrowsingLevel > 0 ? item.BrowsingLevel : InferBrowsingLevel(nsfw);
            pType.Value = string.IsNullOrWhiteSpace(item.MediaType) ? "image" : item.MediaType;
            pW.Value = item.Width;
            pH.Value = item.Height;
            pBaseModel.Value = item.BaseModel ?? "";
            pCreated.Value = item.CreatedAt;
            pPrompt.Value = (object?)item.Prompt ?? DBNull.Value;
            inserted += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return inserted;
    }

    public void UpsertMediaTags(string mediaId, IEnumerable<(string Name, double Confidence)> tags, string source = "user", bool replaceSource = false)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        if (replaceSource)
        {
            using var clear = conn.CreateCommand();
            clear.Transaction = tx;
            clear.CommandText = "DELETE FROM media_tags WHERE media_id = $mid AND source = $src;";
            clear.Parameters.AddWithValue("$mid", mediaId);
            clear.Parameters.AddWithValue("$src", source);
            clear.ExecuteNonQuery();
        }

        using var insertTag = conn.CreateCommand();
        insertTag.Transaction = tx;
        insertTag.CommandText = "INSERT OR IGNORE INTO tags (name) VALUES ($name);";
        var pTagName = insertTag.Parameters.Add("$name", SqliteType.Text);

        using var link = conn.CreateCommand();
        link.Transaction = tx;
        link.CommandText = """
            INSERT INTO media_tags (media_id, tag_id, source, confidence)
            SELECT $mid, id, $src, $conf FROM tags WHERE name = $name
            ON CONFLICT(media_id, tag_id) DO UPDATE SET
                source = CASE WHEN media_tags.source = 'user' THEN 'user' ELSE excluded.source END,
                confidence = CASE WHEN media_tags.source = 'user' THEN media_tags.confidence ELSE excluded.confidence END;
            """;
        link.Parameters.AddWithValue("$mid", mediaId);
        link.Parameters.AddWithValue("$src", source);
        var pLinkName = link.Parameters.Add("$name", SqliteType.Text);
        var pConf = link.Parameters.Add("$conf", SqliteType.Real);

        foreach (var (rawName, conf) in tags)
        {
            string name = rawName.Trim();
            if (name.Length == 0) continue;
            pTagName.Value = name;
            insertTag.ExecuteNonQuery();
            pLinkName.Value = name;
            pConf.Value = conf;
            link.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<MediaTagEntry> GetMediaTags(string mediaId)
    {
        List<MediaTagEntry> list = [];
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.name, mt.source, mt.confidence
            FROM media_tags mt
            JOIN tags t ON t.id = mt.tag_id
            WHERE mt.media_id = $mid
            ORDER BY CASE WHEN mt.source = 'user' THEN 0 ELSE 1 END, mt.confidence DESC, t.name ASC;
            """;
        cmd.Parameters.AddWithValue("$mid", mediaId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(new(reader.GetString(0), reader.IsDBNull(1) ? "user" : reader.GetString(1), reader.IsDBNull(2) ? 1.0 : reader.GetDouble(2)));
        return list;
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

    public Dictionary<string, List<string>> GetCreatorPreviewPaths(int maxPerCreator = 6)
    {
        Dictionary<string, List<(string Path, long PostId)>> raw = new(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT creator, local_path, post_id FROM (
                SELECT creator, local_path, COALESCE(post_id, 0) AS post_id,
                       ROW_NUMBER() OVER (PARTITION BY creator ORDER BY created_at DESC, id DESC) AS rn
                FROM media
                WHERE ignored = 0
                  AND local_path IS NOT NULL AND local_path <> ''
                  AND (media_type IS NULL OR media_type <> 'video')
            )
            WHERE rn <= $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", maxPerCreator * 4);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string creator = reader.GetString(0);
            string path = ToFullPath(reader.GetString(1), creator);
            long postId = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
            if (!ImageOnlyExts.Contains(System.IO.Path.GetExtension(path))) continue;
            if (!raw.TryGetValue(creator, out var bucket))
            {
                bucket = [];
                raw[creator] = bucket;
            }
            if (bucket.Count < maxPerCreator * 4)
                bucket.Add((path, postId));
        }

        Dictionary<string, List<string>> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (creator, items) in raw)
        {
            List<string> picked = [];
            List<string> fallback = [];
            HashSet<long> seenPosts = [];
            foreach (var (path, postId) in items)
            {
                if (picked.Count >= maxPerCreator) break;
                if (!File.Exists(path)) continue;
                if (postId <= 0 || seenPosts.Add(postId))
                    picked.Add(path);
                else if (fallback.Count < maxPerCreator)
                    fallback.Add(path);
            }
            foreach (var path in fallback)
            {
                if (picked.Count >= maxPerCreator) break;
                picked.Add(path);
            }
            if (picked.Count > 0) map[creator] = picked;
        }
        return map;
    }
}
