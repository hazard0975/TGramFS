using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TGramFS.Models;
using TGramFS.Services;

namespace TGramFS.Database
{
    public class NodeRepository
    {
        private readonly DatabaseManager _dbManager;
        private readonly object _sysCacheLock = new object();
        private long _cachedSysGeneration = -1;
        private Node? _cachedRootNode;
        private Node? _cachedTrashNode;

        private static readonly string[] FastDateFormats =
        {
            "yyyy-MM-dd HH:mm:ss.fff",
            "yyyy-MM-dd HH:mm:ss"
        };

        public static string FormatDateTime(DateTime dt) => dt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

        public static DateTime ParseDateTime(object? val)
        {
            if (val == null || val == DBNull.Value) return DateTime.UtcNow;
            if (val is DateTime dt) return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            string str = val.ToString()!;
            if (DateTime.TryParseExact(str, FastDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var exactParsed))
            {
                return DateTime.SpecifyKind(exactParsed, DateTimeKind.Utc);
            }
            if (DateTime.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            }
            return DateTime.SpecifyKind(Convert.ToDateTime(val), DateTimeKind.Utc);
        }

        private static DateTime ParseDateTimeString(string? str)
        {
            if (string.IsNullOrEmpty(str)) return DateTime.UtcNow;
            if (DateTime.TryParseExact(str, FastDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var exactParsed))
            {
                return DateTime.SpecifyKind(exactParsed, DateTimeKind.Utc);
            }
            if (DateTime.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            }
            return DateTime.UtcNow;
        }

        private static Node CloneNode(Node source) => new Node
        {
            Id = source.Id,
            ParentId = source.ParentId,
            OriginalNodeId = source.OriginalNodeId,
            Name = source.Name,
            IsDir = source.IsDir,
            Version = source.Version,
            InTrash = source.InTrash,
            TgMessageId = source.TgMessageId,
            TgPreviewMessageId = source.TgPreviewMessageId,
            TgChannelId = source.TgChannelId,
            Size = source.Size,
            CreatedAt = source.CreatedAt,
            UpdatedAt = source.UpdatedAt,
            InlineData = source.InlineData,
            FileAttributes = source.FileAttributes,
            PhotoPreviewMode = source.PhotoPreviewMode,
            CaptionMode = source.CaptionMode
        };

        public NodeRepository(DatabaseManager dbManager)
        {
            _dbManager = dbManager;
        }

        public string DatabasePath => _dbManager.DatabasePath;

        public event Action? OnNodeChanged;

        public void NotifyNodeChanged()
        {
            try
            {
                OnNodeChanged?.Invoke();
            }
            catch (Exception ex)
            {
                AppLogger.Debug("NodeRepository", $"Ошибка OnNodeChanged: {ex.Message}");
            }
        }

        public void VacuumDatabase() => _dbManager.VacuumDatabase();

        public void ScheduleVacuum(int delayMs = 3000) => _dbManager.ScheduleVacuum(delayMs);

        /// <summary>
        /// Возвращает корневую директорию (диск).
        /// </summary>
        public Node? GetRootNode()
        {
            long gen = _dbManager.DatabaseGeneration;
            lock (_sysCacheLock)
            {
                if (_cachedSysGeneration == gen && _cachedRootNode != null)
                {
                    return CloneNode(_cachedRootNode);
                }
            }

            Node? root;
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT * FROM nodes WHERE parent_id IS NULL AND name = 'Root' LIMIT 1;";
                root = ReadNode(command);
            }

            if (root != null)
            {
                lock (_sysCacheLock)
                {
                    if (_cachedSysGeneration != gen)
                    {
                        _cachedTrashNode = null;
                        _cachedSysGeneration = gen;
                    }
                    _cachedRootNode = root;
                    return CloneNode(root);
                }
            }

            return null;
        }

        /// <summary>
        /// Выполняет поиск узла по пути, например "/Music/Track.mp3"
        /// </summary>
        public Node? GetNodeByPath(string path) => GetNodeByPathWithParent(path, out _);

        /// <summary>
        /// Выполняет поиск узла по пути за одно подключение к БД, а при промахе на последнем сегменте
        /// возвращает найденный родительский узел через <paramref name="lastSegmentParent"/>.
        /// </summary>
        public Node? GetNodeByPathWithParent(string path, out Node? lastSegmentParent)
        {
            lastSegmentParent = null;
            if (string.IsNullOrEmpty(path) || path == "/")
                return GetRootNode();

            string[] parts = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return GetRootNode();

            Node? currentNode = GetRootNode();
            if (currentNode == null)
            {
                AppLogger.Debug("NodeRepository", $"[GetNodeByPath NULL] Поиск пути '{path}' прерван: корневой узел равен null.");
                return null;
            }

            bool insideTrash = false;

            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM nodes WHERE parent_id = @parentId AND name = @name COLLATE NOCASE AND in_trash = @inTrash LIMIT 1;";
            var pParentId = command.Parameters.Add("@parentId", SqliteType.Integer);
            var pName = command.Parameters.Add("@name", SqliteType.Text);
            var pInTrash = command.Parameters.Add("@inTrash", SqliteType.Integer);

            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                Node prevNode = currentNode;

                if (!insideTrash && i == 0 && part.Equals(".Trash", StringComparison.OrdinalIgnoreCase) && currentNode.ParentId == null)
                {
                    if (TryGetCachedTrashNode(out var cachedTrash))
                    {
                        currentNode = cachedTrash;
                        insideTrash = true;
                        continue;
                    }

                    int rootId = currentNode.Id;
                    pParentId.Value = rootId;
                    pName.Value = part;
                    pInTrash.Value = 0;
                    currentNode = ReadNode(command);
                    if (currentNode == null)
                    {
                        AppLogger.Warn("NodeRepository", $"[GetNodeByPath NOT FOUND] Не найдена системная корзина '.Trash' в корне (Root ID={rootId}).");
                        if (i == parts.Length - 1) lastSegmentParent = prevNode;
                        return null;
                    }
                    CacheTrashNode(currentNode);
                    insideTrash = true;
                    continue;
                }

                pParentId.Value = currentNode.Id;
                pName.Value = part;
                pInTrash.Value = insideTrash ? 1 : 0;
                currentNode = ReadNode(command);

                if (currentNode == null)
                {
                    if (i == parts.Length - 1)
                    {
                        lastSegmentParent = prevNode;
                    }
                    AppLogger.Debug("NodeRepository", $"[GetNodeByPath NULL] Поиск пути '{path}' прерван: не найден элемент '{part}' (ParentId={prevNode.Id}).");
                    return null;
                }
            }

            return currentNode;
        }

        /// <summary>
        /// Возвращает узел по ID.
        /// </summary>
        public Node? GetNodeById(int nodeId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT * FROM nodes WHERE id = @nodeId LIMIT 1;";
                command.Parameters.AddWithValue("@nodeId", nodeId);
                return ReadNode(command);
            }
        }

        /// <summary>
        /// Формирует полный логический путь к узлу от корня (например, "/Music/Rock/Queen/song.mp3")
        /// </summary>
        public string GetNodeFullPath(int nodeId)
        {
            var root = GetRootNode();
            if (root != null && nodeId == root.Id) return "/";

            var parts = new List<string>();
            int currentId = nodeId;

            using (var connection = _dbManager.GetConnection())
            {
                while (currentId > 0 && (root == null || currentId != root.Id))
                {
                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.CommandText = "SELECT parent_id, name FROM nodes WHERE id = @id LIMIT 1;";
                        cmd.Parameters.AddWithValue("@id", currentId);
                        using (var reader = cmd.ExecuteReader())
                        {
                            if (!reader.Read()) break;
                            string name = reader["name"]?.ToString() ?? "";
                            if (!string.IsNullOrEmpty(name))
                            {
                                parts.Add(name);
                            }
                            if (reader.IsDBNull(0)) break;
                            currentId = Convert.ToInt32(reader["parent_id"]);
                        }
                    }
                }
            }

            if (parts.Count == 0) return "/";
            parts.Reverse();
            return "/" + string.Join("/", parts);
        }

        /// <summary>
        /// Формирует полный путь к узлу с подписью версии (_vN) перед расширением для Telegram Caption.
        /// Например: "/Music/Rock/Queen/01. Bohemian Rhapsody_v1.mp3"
        /// </summary>
        public string GetNodeFullPathWithVersion(int nodeId)
        {
            var node = GetNodeById(nodeId);
            if (node == null) return "/";

            string parentPath = node.ParentId.HasValue ? GetNodeFullPath(node.ParentId.Value) : "";
            if (parentPath == "/") parentPath = "";

            int version = node.Version > 0 ? node.Version : 1;
            string nameWithVersion;
            if (node.IsDir)
            {
                nameWithVersion = $"{node.Name}_v{version}";
            }
            else
            {
                string ext = Path.GetExtension(node.Name);
                string nameWithoutExt = Path.GetFileNameWithoutExtension(node.Name);
                nameWithVersion = $"{nameWithoutExt}_v{version}{ext}";
            }

            return $"{parentPath}/{nameWithVersion}";
        }

        /// <summary>
        /// Вычисляет следующий номер версии для файла в указанной директории (1 для нового файла, N+1 при перезаписи)
        /// </summary>
        public int GetNextVersionForFile(int parentId, string fileName)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT version, size, tg_message_id, inline_data FROM nodes WHERE parent_id = @parentId AND name = @name AND in_trash = 0 LIMIT 1;";
                command.Parameters.AddWithValue("@parentId", parentId);
                command.Parameters.AddWithValue("@name", fileName);
                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        bool hasTg = !reader.IsDBNull(reader.GetOrdinal("tg_message_id"));
                        bool hasInline = !reader.IsDBNull(reader.GetOrdinal("inline_data"));
                        int currentVersion = Convert.ToInt32(reader["version"]);

                        // Если у узла еще нет привязанных данных в Telegram и нет локального inline_data,
                        // значит это заготовка создаваемого файла (первичная версия 1), а не перезапись!
                        if (!hasTg && !hasInline)
                        {
                            return Math.Max(1, currentVersion);
                        }

                        return currentVersion + 1;
                    }
                }
            }
            return 1;
        }

        /// <summary>
        /// Проверяет, находится ли узел (или его родительская папка) в корзине (.Trash)
        /// </summary>
        public bool IsNodeInTrash(int nodeId)
        {
            var root = GetRootNode();
            int rootId = root?.Id ?? 1;
            if (nodeId == rootId) return false;

            var trash = EnsureTrashFolder();
            if (nodeId == trash.Id) return true;

            using var connection = _dbManager.GetConnection();
            return IsNodeInTrashInternal(connection, nodeId, rootId, trash.Id);
        }

        private static bool IsNodeInTrashInternal(SqliteConnection connection, int nodeId, int rootId, int trashId)
        {
            if (nodeId == rootId) return false;
            if (nodeId == trashId) return true;

            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                WITH RECURSIVE anc(id, parent_id, in_trash, depth) AS (
                    SELECT id, parent_id, in_trash, 0 FROM nodes WHERE id = @nodeId
                    UNION ALL
                    SELECT n.id, n.parent_id, n.in_trash, a.depth + 1
                    FROM nodes n
                    JOIN anc a ON n.id = a.parent_id
                    WHERE a.in_trash = 0 AND a.id != @trashId AND a.id != @rootId AND a.parent_id IS NOT NULL AND a.depth < 128
                )
                SELECT 1 FROM anc WHERE in_trash = 1 OR id = @trashId LIMIT 1;";
            cmd.Parameters.AddWithValue("@nodeId", nodeId);
            cmd.Parameters.AddWithValue("@trashId", trashId);
            cmd.Parameters.AddWithValue("@rootId", rootId);
            return cmd.ExecuteScalar() != null;
        }

        /// <summary>
        /// Воспроизводит (зеркалирует) иерархию родительских папок внутри корзины (.Trash)
        /// и возвращает ID целевой папки в корзине.
        /// </summary>
        public int EnsureTrashHierarchyForParent(int originalParentId)
        {
            var root = GetRootNode();
            if (root == null || originalParentId == root.Id)
            {
                return EnsureTrashFolder().Id;
            }

            if (IsNodeInTrash(originalParentId))
            {
                return originalParentId;
            }

            var chain = new List<(string Name, long? TgChannelId)>();
            var visitedIds = new HashSet<int>();
            using (var connection = _dbManager.GetConnection())
            {
                int currentId = originalParentId;
                while (currentId != root.Id && visitedIds.Add(currentId))
                {
                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.CommandText = "SELECT id, parent_id, name, is_dir, tg_channel_id FROM nodes WHERE id = @id LIMIT 1;";
                        cmd.Parameters.AddWithValue("@id", currentId);
                        using (var reader = cmd.ExecuteReader())
                        {
                            if (!reader.Read()) break;
                            string name = reader["name"].ToString() ?? "";
                            long? tgChannelId = !reader.IsDBNull(4) ? reader.GetInt64(4) : (long?)null;
                            if (!string.IsNullOrEmpty(name))
                            {
                                chain.Add((name, tgChannelId));
                            }
                            if (reader.IsDBNull(1)) break;
                            currentId = Convert.ToInt32(reader["parent_id"]);
                        }
                    }
                }
            }

            chain.Reverse();

            var trash = EnsureTrashFolder();
            int currentTrashParentId = trash.Id;

            long primaryChannelId = GetPrimaryTelegramChannel()?.ChannelId ?? 0;
            string dateSuffix = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            using (var connection = _dbManager.GetConnection())
            {
                for (int i = 0; i < chain.Count; i++)
                {
                    var item = chain[i];
                    bool isTopLevel = (i == 0);
                    bool isBoundCustomChannel = item.TgChannelId.HasValue
                        && item.TgChannelId.Value != 0
                        && (primaryChannelId == 0 || item.TgChannelId.Value != primaryChannelId);

                    string baseMirrorName = (isTopLevel || isBoundCustomChannel)
                        ? $"{item.Name} ({dateSuffix})"
                        : item.Name;

                    int? foundId = null;
                    string candidateName = baseMirrorName;
                    int duplicateIndex = 1;

                    while (true)
                    {
                        using (var searchCmd = connection.CreateCommand())
                        {
                            searchCmd.CommandText = "SELECT id, is_dir, tg_channel_id FROM nodes WHERE parent_id = @parentId AND name = @name COLLATE NOCASE AND in_trash = 1 LIMIT 1;";
                            searchCmd.Parameters.AddWithValue("@parentId", currentTrashParentId);
                            searchCmd.Parameters.AddWithValue("@name", candidateName);
                            using (var reader = searchCmd.ExecuteReader())
                            {
                                if (!reader.Read())
                                {
                                    break;
                                }

                                bool isDir = reader.GetInt32(1) == 1;
                                long tgCh = !reader.IsDBNull(2) ? reader.GetInt64(2) : 0;
                                bool isUnboundMirror = isDir && (tgCh == 0 || (primaryChannelId != 0 && tgCh == primaryChannelId));
                                if (isUnboundMirror)
                                {
                                    foundId = reader.GetInt32(0);
                                    break;
                                }
                            }
                        }

                        duplicateIndex++;
                        candidateName = $"{baseMirrorName} ({duplicateIndex})";
                    }

                    if (foundId.HasValue)
                    {
                        currentTrashParentId = foundId.Value;
                    }
                    else
                    {
                        using (var insertCmd = connection.CreateCommand())
                        {
                            insertCmd.CommandText = "INSERT INTO nodes (parent_id, name, is_dir, in_trash) VALUES (@parentId, @name, 1, 1); SELECT last_insert_rowid();";
                            insertCmd.Parameters.AddWithValue("@parentId", currentTrashParentId);
                            insertCmd.Parameters.AddWithValue("@name", candidateName);
                            currentTrashParentId = Convert.ToInt32(insertCmd.ExecuteScalar());
                        }
                    }
                }
            }

            return currentTrashParentId;
        }

        /// <summary>
        /// Получает всех потомков (папки и файлы) для указанной директории
        /// </summary>
        public List<Node> GetChildren(int parentId)
        {
            var children = new List<Node>();
            var root = GetRootNode();
            int rootId = root?.Id ?? 1;
            var trash = EnsureTrashFolder();

            using (var connection = _dbManager.GetConnection())
            {
                bool isTrash;
                if (parentId == rootId)
                {
                    isTrash = false;
                }
                else if (parentId == trash.Id)
                {
                    isTrash = true;
                }
                else
                {
                    isTrash = IsNodeInTrashInternal(connection, parentId, rootId, trash.Id);
                }

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = isTrash
                        ? "SELECT * FROM nodes WHERE parent_id = @parentId AND in_trash = 1;"
                        : "SELECT * FROM nodes WHERE parent_id = @parentId AND in_trash = 0;";
                    command.Parameters.AddWithValue("@parentId", parentId);

                    using (var reader = command.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            var ordinals = NodeColumnOrdinals.FromReader(reader);
                            do
                            {
                                children.Add(MapReaderToNode(reader, in ordinals));
                            } while (reader.Read());
                        }
                    }
                }
            }
            return children;
        }

        /// <summary>
        /// Возвращает дочерний узел по имени внутри указанной директории (без учета регистра)
        /// </summary>
        public Node? GetChildByName(int parentId, string name, bool inTrash = false)
        {
            if (string.IsNullOrEmpty(name)) return null;
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT * FROM nodes WHERE parent_id = @parentId AND name = @name AND in_trash = @inTrash LIMIT 1;";
                command.Parameters.AddWithValue("@parentId", parentId);
                command.Parameters.AddWithValue("@name", name);
                command.Parameters.AddWithValue("@inTrash", inTrash ? 1 : 0);
                return ReadNode(command);
            }
        }


        /// <summary>
        /// Создает новую папку.
        /// </summary>
        public bool CreateFolder(int parentId, string name, long? tgChannelId = null)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                // Проверяем, нет ли уже такого узла
                command.CommandText = "SELECT COUNT(*) FROM nodes WHERE parent_id = @parentId AND name = @name AND in_trash = 0;";
                command.Parameters.AddWithValue("@parentId", parentId);
                command.Parameters.AddWithValue("@name", name);
                long count = Convert.ToInt64(command.ExecuteScalar() ?? 0);
                if (count > 0) return false; // Уже существует

                command.CommandText = "INSERT INTO nodes (parent_id, name, is_dir, tg_channel_id) VALUES (@parentId, @name, 1, @tgChannelId);";
                command.Parameters.AddWithValue("@parentId", parentId);
                command.Parameters.AddWithValue("@name", name);
                command.Parameters.AddWithValue("@tgChannelId", (object?)tgChannelId ?? DBNull.Value);
                command.ExecuteNonQuery();
                NotifyNodeChanged();
                return true;
            }
        }

        /// <summary>
        /// Гарантирует существование всей цепочки родительских каталогов по указанному пути (по аналогии с mkdir -p).
        /// Если какие-либо промежуточные папки отсутствуют, они автоматически создаются в SQLite.
        /// Возвращает узел конечной папки или null в случае ошибки / запрета.
        /// </summary>
        public Node? EnsureDirectoryPathExists(string directoryPath)
        {
            if (string.IsNullOrEmpty(directoryPath) || directoryPath == "/")
            {
                return GetRootNode();
            }

            // Запрещаем автоматическое создание путей внутри корзины
            if (directoryPath.Equals("/.Trash", StringComparison.OrdinalIgnoreCase) ||
                directoryPath.StartsWith("/.Trash/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var root = GetRootNode();
            if (root == null) return null;

            string[] parts = directoryPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            Node currentNode = root;
            bool createdAny = false;

            using (var connection = _dbManager.GetConnection())
            {
                foreach (var part in parts)
                {
                    // Ищем существующую активную (не удаленную) директорию с таким именем
                    Node? nextNode = null;
                    using (var searchCmd = connection.CreateCommand())
                    {
                        searchCmd.CommandText = "SELECT * FROM nodes WHERE parent_id = @parentId AND name = @name AND in_trash = 0 LIMIT 1;";
                        searchCmd.Parameters.AddWithValue("@parentId", currentNode.Id);
                        searchCmd.Parameters.AddWithValue("@name", part);
                        nextNode = ReadNode(searchCmd);
                    }

                    if (nextNode != null)
                    {
                        if (!nextNode.IsDir)
                        {
                            // Если на пути встретился файл вместо каталога, создать подпапку нельзя
                            return null;
                        }
                        currentNode = nextNode;
                    }
                    else
                    {
                        // Папка отсутствует — атомарно создаем её
                        using (var insertCmd = connection.CreateCommand())
                        {
                            insertCmd.CommandText = "INSERT INTO nodes (parent_id, name, is_dir, in_trash, tg_channel_id) VALUES (@parentId, @name, 1, 0, @tgChannelId); SELECT last_insert_rowid();";
                            insertCmd.Parameters.AddWithValue("@parentId", currentNode.Id);
                            insertCmd.Parameters.AddWithValue("@name", part);
                            insertCmd.Parameters.AddWithValue("@tgChannelId", DBNull.Value);
                            int newFolderId = Convert.ToInt32(insertCmd.ExecuteScalar());
                            createdAny = true;

                            using (var fetchCmd = connection.CreateCommand())
                            {
                                fetchCmd.CommandText = "SELECT * FROM nodes WHERE id = @id LIMIT 1;";
                                fetchCmd.Parameters.AddWithValue("@id", newFolderId);
                                var created = ReadNode(fetchCmd);
                                if (created == null) return null;
                                currentNode = created;
                            }
                        }
                    }
                }
            }

            if (createdAny)
            {
                NotifyNodeChanged();
            }

            return currentNode;
        }

        /// <summary>
        /// Мягкое удаление (перемещение в корзину с сохранением структуры каталогов)
        /// </summary>
        public void SoftDeleteNode(int nodeId)
        {
            var node = GetNodeById(nodeId);
            if (node == null) return;

            // Защита: если узел уже удален или находится в корзине, повторное мягкое удаление не требуется
            if (node.InTrash || IsNodeInTrash(node.Id))
            {
                AppLogger.Warn("NodeRepository", $"Попытка мягкого удаления узла ID {node.Id} ('{node.Name}'), который уже находится в корзине. Операция пропущена.");
                return;
            }

            var root = GetRootNode();
            int originalParentId = node.ParentId ?? root?.Id ?? 1;

            int targetTrashParentId = EnsureTrashHierarchyForParent(originalParentId);

            // Собираем точный список перемещаемых файлов ДО выполнения операции в БД,
            // чтобы обновить подписи ТОЛЬКО для них (и только если подписи были включены в исходной папке)
            var movedFiles = new List<Node>();
            GetFilesRecursive(nodeId, movedFiles);
            var captionFiles = movedFiles.Where(f => GetEffectiveCaptionsEnabled(f.ParentId)).ToList();

            long primaryChannelId = GetPrimaryTelegramChannel()?.ChannelId ?? 0;
            bool isBoundCustomFolder = node.IsDir
                && node.TgChannelId.HasValue
                && node.TgChannelId.Value != 0
                && (primaryChannelId == 0 || node.TgChannelId.Value != primaryChannelId);

            using (var connection = _dbManager.GetConnection())
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    if (node.IsDir)
                    {
                        string finalName = node.Name;
                        int duplicateIndex = 1;
                        string? collisionTimestamp = isBoundCustomFolder
                            ? DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)
                            : null;

                        while (true)
                        {
                            using (var checkCmd = connection.CreateCommand())
                            {
                                checkCmd.Transaction = transaction;
                                checkCmd.CommandText = "SELECT COUNT(*) FROM nodes WHERE parent_id = @parentId AND name = @name COLLATE NOCASE AND in_trash = 1 AND id != @nodeId;";
                                checkCmd.Parameters.AddWithValue("@parentId", targetTrashParentId);
                                checkCmd.Parameters.AddWithValue("@name", finalName);
                                checkCmd.Parameters.AddWithValue("@nodeId", nodeId);
                                long count = Convert.ToInt64(checkCmd.ExecuteScalar() ?? 0);
                                if (count == 0) break;

                                duplicateIndex++;
                                if (isBoundCustomFolder && collisionTimestamp != null)
                                {
                                    finalName = duplicateIndex == 2
                                        ? $"{node.Name} ({collisionTimestamp})"
                                        : $"{node.Name} ({collisionTimestamp}) ({duplicateIndex - 1})";
                                }
                                else
                                {
                                    finalName = $"{node.Name} ({duplicateIndex})";
                                }
                            }
                        }

                        using (var command = connection.CreateCommand())
                        {
                            command.Transaction = transaction;
                            command.CommandText = "UPDATE nodes SET in_trash = 1, parent_id = @trashParentId, name = @name, updated_at = CURRENT_TIMESTAMP WHERE id = @nodeId;";
                            command.Parameters.AddWithValue("@trashParentId", targetTrashParentId);
                            command.Parameters.AddWithValue("@name", finalName);
                            command.Parameters.AddWithValue("@nodeId", nodeId);
                            command.ExecuteNonQuery();
                        }

                        UpdateChildrenTrashStateRecursive(connection, transaction, nodeId, 1);
                    }
                    else
                    {
                        string finalName = node.Name;
                        int duplicateIndex = 1;
                        string baseName = System.IO.Path.GetFileNameWithoutExtension(node.Name);
                        string ext = System.IO.Path.GetExtension(node.Name);

                        while (true)
                        {
                            using (var checkCmd = connection.CreateCommand())
                            {
                                checkCmd.Transaction = transaction;
                                checkCmd.CommandText = "SELECT COUNT(*) FROM nodes WHERE parent_id = @parentId AND name = @name AND in_trash = 1 AND id != @nodeId;";
                                checkCmd.Parameters.AddWithValue("@parentId", targetTrashParentId);
                                checkCmd.Parameters.AddWithValue("@name", finalName);
                                checkCmd.Parameters.AddWithValue("@nodeId", nodeId);
                                long count = Convert.ToInt64(checkCmd.ExecuteScalar() ?? 0);
                                if (count == 0) break;

                                duplicateIndex++;
                                finalName = $"{baseName} ({duplicateIndex}){ext}";
                            }
                        }

                        using (var command = connection.CreateCommand())
                        {
                            command.Transaction = transaction;
                            command.CommandText = "UPDATE nodes SET in_trash = 1, parent_id = @trashParentId, name = @name, updated_at = CURRENT_TIMESTAMP WHERE id = @nodeId;";
                            command.Parameters.AddWithValue("@trashParentId", targetTrashParentId);
                            command.Parameters.AddWithValue("@name", finalName);
                            command.Parameters.AddWithValue("@nodeId", nodeId);
                            command.ExecuteNonQuery();
                        }
                    }

                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }

            // Ставим в очередь обновление подписей на #trash ТОЛЬКО для реально перемещенных файлов с включёнными подписями
            if (captionFiles.Count > 0)
            {
                try
                {
                    EnqueueCaptionUpdatesForFiles(captionFiles);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Database", $"Не удалось поставить в очередь обновление подписей корзины: {ex.Message}");
                }
            }

            NotifyNodeChanged();
        }

        /// <summary>
        /// Проверяет, является ли папка корзиной (.Trash)
        /// </summary>
        public bool IsTrashFolder(int nodeId)
        {
            var trash = EnsureTrashFolder();
            return nodeId == trash.Id;
        }

        /// <summary>
        /// Обрабатывает обнаружение утраченного в Telegram файла (сообщение удалено или не содержит медиа):
        /// 1. Фиксирует запись в logs/lost_files.txt
        /// 2. Перемещает узел в корзину .Trash с сохранением структуры каталогов
        /// </summary>
        public void HandleLostFile(int nodeId, int tgMessageId, string reason)
        {
            var node = GetNodeById(nodeId);
            if (node == null || node.InTrash) return;

            string fullPath = GetNodeFullPath(nodeId);
            AppLogger.LogLostFile(fullPath, node.Size, tgMessageId, nodeId, reason);
            AppLogger.Warn("NodeRepository", $"[LostFile] Файл '{fullPath}' (ID {nodeId}, MsgId: {tgMessageId}) отсутствует в Telegram. Перемещение в .Trash...");

            try
            {
                SoftDeleteNode(nodeId);
            }
            catch (Exception ex)
            {
                AppLogger.Error("NodeRepository", $"Ошибка перемещения утерянного файла ID {nodeId} в корзину: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Обрабатывает обнаружение утраченного в Telegram сообщения по его Message ID:
        /// находит все ассоциированные узлы и перемещает их в .Trash
        /// </summary>
        public void HandleLostFileByMessageId(int messageId, string reason, int? specificNodeId = null, long? channelId = null)
        {
            if (specificNodeId.HasValue && specificNodeId.Value > 0)
            {
                HandleLostFile(specificNodeId.Value, messageId, reason);
                return;
            }

            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            if (channelId.HasValue && channelId.Value != 0)
            {
                long? primaryId = GetPrimaryTelegramChannel()?.ChannelId;
                bool isPrimary = primaryId.HasValue && primaryId.Value == channelId.Value;
                command.CommandText = isPrimary
                    ? "SELECT id FROM nodes WHERE tg_message_id = @msgId AND in_trash = 0 AND (tg_channel_id = @chId OR tg_channel_id IS NULL OR tg_channel_id = 0);"
                    : "SELECT id FROM nodes WHERE tg_message_id = @msgId AND in_trash = 0 AND tg_channel_id = @chId;";
                command.Parameters.AddWithValue("@chId", channelId.Value);
            }
            else
            {
                command.CommandText = "SELECT id FROM nodes WHERE tg_message_id = @msgId AND in_trash = 0;";
            }
            command.Parameters.AddWithValue("@msgId", messageId);
            var nodeIds = new List<int>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    nodeIds.Add(reader.GetInt32(0));
                }
            }

            if (nodeIds.Count > 0)
            {
                foreach (int nId in nodeIds)
                {
                    HandleLostFile(nId, messageId, reason);
                }
            }
            else
            {
                AppLogger.LogLostFile("Неизвестный путь (узел не найден)", 0, messageId, null, reason);
            }
        }

        /// <summary>
        /// Одиночное перманентное удаление из базы данных
        /// </summary>
        public void PermanentDeleteNode(int nodeId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM nodes WHERE id = @nodeId;";
                command.Parameters.AddWithValue("@nodeId", nodeId);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Пакетное транзакционное удаление из базы данных для высокой производительности
        /// </summary>
        public void PermanentDeleteNodes(List<int> nodeIds)
        {
            if (nodeIds == null || nodeIds.Count == 0) return;

            using (var connection = _dbManager.GetConnection())
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    using (var command = connection.CreateCommand())
                    {
                        command.Transaction = transaction;
                        command.CommandText = "DELETE FROM nodes WHERE id = @id;";
                        var idParam = command.Parameters.Add("@id", SqliteType.Integer);

                        foreach (var id in nodeIds)
                        {
                            idParam.Value = id;
                            command.ExecuteNonQuery();
                        }
                    }
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }

        /// <summary>
        /// Рекурсивно собирает узел и всех его потомков (всю физическую ветку поддерева папки)
        /// </summary>
        public List<Node> GetSubtreeNodes(int rootNodeId)
        {
            var result = new List<Node>();
            var rootNode = GetNodeById(rootNodeId);
            if (rootNode == null) return result;

            result.Add(rootNode);
            if (rootNode.IsDir)
            {
                CollectSubtreeRecursive(rootNode.Id, result);
            }

            return result;
        }

        private void CollectSubtreeRecursive(int parentId, List<Node> result)
        {
            var children = GetChildren(parentId);
            foreach (var child in children)
            {
                result.Add(child);
                if (child.IsDir)
                {
                    CollectSubtreeRecursive(child.Id, result);
                }
            }
        }

        /// <summary>
        /// Собирает все физические узлы поддерева по parent_id (независимо от флага in_trash)
        /// в безопасном для удаления порядке снизу вверх: сначала файлы, затем папки от самых глубоких к корню.
        /// </summary>
        public List<Node> GetPhysicalSubtreeNodesBottomUp(int rootNodeId)
        {
            var collected = new List<(Node Node, int Depth)>();
            var rootNode = GetNodeById(rootNodeId);
            if (rootNode == null) return new List<Node>();

            var visited = new HashSet<int> { rootNode.Id };
            collected.Add((rootNode, 0));

            if (rootNode.IsDir)
            {
                using var connection = _dbManager.GetConnection();
                var currentLevelIds = new List<int> { rootNode.Id };
                int depth = 1;
                const int chunkSize = 500;

                while (currentLevelIds.Count > 0)
                {
                    var nextLevelIds = new List<int>();

                    for (int offset = 0; offset < currentLevelIds.Count; offset += chunkSize)
                    {
                        int count = Math.Min(chunkSize, currentLevelIds.Count - offset);
                        using var cmd = connection.CreateCommand();
                        var paramNames = new string[count];
                        for (int i = 0; i < count; i++)
                        {
                            string pName = $"@pid{i}";
                            paramNames[i] = pName;
                            cmd.Parameters.AddWithValue(pName, currentLevelIds[offset + i]);
                        }

                        cmd.CommandText = $"SELECT * FROM nodes WHERE parent_id IN ({string.Join(",", paramNames)});";
                        using var reader = cmd.ExecuteReader();
                        while (reader.Read())
                        {
                            var child = MapReaderToNode(reader);
                            if (visited.Add(child.Id))
                            {
                                collected.Add((child, depth));
                                if (child.IsDir)
                                {
                                    nextLevelIds.Add(child.Id);
                                }
                            }
                        }
                    }

                    currentLevelIds = nextLevelIds;
                    depth++;
                }
            }

            return collected
                .OrderBy(x => x.Node.IsDir ? 1 : 0)
                .ThenByDescending(x => x.Depth)
                .ThenByDescending(x => x.Node.Id)
                .Select(x => x.Node)
                .ToList();
        }

        /// <summary>
        /// Собирает файлы для миграции в новый канал Telegram.
        /// Если дочерняя подпапка уже имеет собственный уникальный tg_channel_id,
        /// её ветка полностью пропускается вместе со всеми её файлами.
        /// </summary>
        public List<Node> GetFilesForChannelMigration(int rootFolderId)
        {
            var result = new List<Node>();
            CollectMigrationFilesRecursive(rootFolderId, result);
            return result;
        }

        private void CollectMigrationFilesRecursive(int currentFolderId, List<Node> result)
        {
            var children = GetChildren(currentFolderId);
            foreach (var child in children)
            {
                if (child.IsDir)
                {
                    // Если у вложенной папки есть свой собственный привязанный канал — пропускаем её ветку целиком
                    if (child.TgChannelId.HasValue && child.TgChannelId.Value != 0)
                    {
                        continue;
                    }
                    CollectMigrationFilesRecursive(child.Id, result);
                }
                else if (child.TgMessageId.HasValue && child.TgMessageId.Value > 0)
                {
                    result.Add(child);
                }
            }
        }

        /// <summary>
        /// Атомарно помещает ID сообщений Telegram в персистентную очередь pending_deletions
        /// и удаляет сами узлы из таблицы nodes в единой транзакции SQLite (гарантированно снизу вверх: потомки до родителей).
        /// Гарантирует мгновенное исчезновение файлов из файловой системы и надежное фоновое удаление из Telegram.
        /// </summary>
        public void EnqueuePermanentDeletion(List<(int MessageId, long ChannelId)> items, List<int> dbNodeIds)
        {
            var uniqueItems = (items != null) ? items.Where(x => x.MessageId > 0).GroupBy(x => x.MessageId).Select(g => g.First()).ToList() : new List<(int MessageId, long ChannelId)>();
            var uniqueNodeIds = (dbNodeIds != null) ? dbNodeIds.Where(id => id > 0).Distinct().ToList() : new List<int>();
            int nodeCount = uniqueNodeIds.Count;

            AppLogger.Info("Database", $"[EnqueuePermanentDeletion] Транзакция перманентного удаления: {nodeCount} узлов из БД, {uniqueItems.Count} уникальных сообщений Telegram в очередь pending_deletions.");
            if (uniqueItems.Count > 0)
            {
                AppLogger.Debug("Database", $"[EnqueuePermanentDeletion] Список Telegram Message ID для очистки: [{string.Join(", ", uniqueItems.Select(x => $"{x.MessageId} (ch:{x.ChannelId})"))}]");
            }
            if (nodeCount > 0)
            {
                AppLogger.Debug("Database", $"[EnqueuePermanentDeletion] Список ID узлов БД для удаления: [{string.Join(", ", uniqueNodeIds)}]");
            }

            const int chunkSize = 500;

            using (var connection = _dbManager.GetConnection())
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    // Гарантированно подтягиваем все сегменты составных файлов (node_parts) для удаляемых узлов с разбивкой по чанкам
                    if (uniqueNodeIds.Count > 0)
                    {
                        var seenMsgIds = new HashSet<int>(uniqueItems.Select(u => u.MessageId));
                        for (int offset = 0; offset < uniqueNodeIds.Count; offset += chunkSize)
                        {
                            int count = Math.Min(chunkSize, uniqueNodeIds.Count - offset);
                            using var partCmd = connection.CreateCommand();
                            partCmd.Transaction = transaction;
                            var paramNames = new string[count];
                            for (int i = 0; i < count; i++)
                            {
                                string pName = $"@nid{i}";
                                paramNames[i] = pName;
                                partCmd.Parameters.AddWithValue(pName, uniqueNodeIds[offset + i]);
                            }
                            partCmd.CommandText = $"SELECT tg_message_id, tg_channel_id FROM node_parts WHERE node_id IN ({string.Join(",", paramNames)});";
                            using var partReader = partCmd.ExecuteReader();
                            while (partReader.Read())
                            {
                                int pMsgId = partReader.GetInt32(0);
                                long pChId = partReader.GetInt64(1);
                                if (pMsgId > 0 && seenMsgIds.Add(pMsgId))
                                {
                                    uniqueItems.Add((pMsgId, pChId));
                                }
                            }
                        }
                    }

                    if (uniqueItems.Count > 0)
                    {
                        using (var insertCmd = connection.CreateCommand())
                        {
                            insertCmd.Transaction = transaction;
                            insertCmd.CommandText = "INSERT INTO pending_deletions (tg_message_id, channel_id) VALUES (@msgId, @channelId);";
                            var msgIdParam = insertCmd.Parameters.Add("@msgId", SqliteType.Integer);
                            var channelIdParam = insertCmd.Parameters.Add("@channelId", SqliteType.Integer);

                            foreach (var item in uniqueItems)
                            {
                                msgIdParam.Value = item.MessageId;
                                channelIdParam.Value = item.ChannelId;
                                insertCmd.ExecuteNonQuery();
                            }
                        }
                    }

                    if (uniqueNodeIds.Count > 0)
                    {
                        // Чистим связанные фоновые задачи для удаляемых узлов
                        for (int offset = 0; offset < uniqueNodeIds.Count; offset += chunkSize)
                        {
                            int count = Math.Min(chunkSize, uniqueNodeIds.Count - offset);
                            using var cleanupCmd = connection.CreateCommand();
                            cleanupCmd.Transaction = transaction;
                            var paramNames = new string[count];
                            for (int i = 0; i < count; i++)
                            {
                                string pName = $"@cid{i}";
                                paramNames[i] = pName;
                                cleanupCmd.Parameters.AddWithValue(pName, uniqueNodeIds[offset + i]);
                            }
                            string inClause = string.Join(",", paramNames);
                            cleanupCmd.CommandText = $"DELETE FROM pending_caption_updates WHERE node_id IN ({inClause}); DELETE FROM pending_channel_migrations WHERE node_id IN ({inClause}); DELETE FROM pending_virtual_forwards WHERE target_node_id IN ({inClause});";
                            cleanupCmd.ExecuteNonQuery();
                        }

                        // Сортируем удаляемые узлы топологически снизу вверх (листья -> родители),
                        // чтобы FOREIGN KEY (parent_id) REFERENCES nodes(id) никогда не нарушался независимо от порядка входного списка
                        var orderedDeleteIds = SortNodeIdsBottomUp(connection, transaction, uniqueNodeIds, chunkSize);

                        using (var deleteCmd = connection.CreateCommand())
                        {
                            deleteCmd.Transaction = transaction;
                            deleteCmd.CommandText = "DELETE FROM nodes WHERE id = @id;";
                            var idParam = deleteCmd.Parameters.Add("@id", SqliteType.Integer);

                            foreach (var id in orderedDeleteIds)
                            {
                                idParam.Value = id;
                                deleteCmd.ExecuteNonQuery();
                            }
                        }
                    }

                    transaction.Commit();
                    AppLogger.Info("Database", $"[EnqueuePermanentDeletion] Транзакция успешно зафиксирована.");
                    NotifyNodeChanged();
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    AppLogger.Error("Database", $"[EnqueuePermanentDeletion] Сбой транзакции перманентного удаления: {ex.Message}", ex);
                    throw;
                }
            }
        }

        private static List<int> SortNodeIdsBottomUp(SqliteConnection connection, SqliteTransaction transaction, List<int> uniqueNodeIds, int chunkSize)
        {
            if (uniqueNodeIds.Count <= 1) return uniqueNodeIds;

            var nodeSet = new HashSet<int>(uniqueNodeIds);
            var parentById = new Dictionary<int, int?>(uniqueNodeIds.Count);
            var childCount = new Dictionary<int, int>(uniqueNodeIds.Count);
            foreach (var id in uniqueNodeIds)
            {
                childCount[id] = 0;
            }

            for (int offset = 0; offset < uniqueNodeIds.Count; offset += chunkSize)
            {
                int count = Math.Min(chunkSize, uniqueNodeIds.Count - offset);
                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                var paramNames = new string[count];
                for (int i = 0; i < count; i++)
                {
                    string pName = $"@nid{i}";
                    paramNames[i] = pName;
                    cmd.Parameters.AddWithValue(pName, uniqueNodeIds[offset + i]);
                }

                cmd.CommandText = $"SELECT id, parent_id FROM nodes WHERE id IN ({string.Join(",", paramNames)});";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    int id = reader.GetInt32(0);
                    int? parentId = reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1);
                    parentById[id] = parentId;
                    if (parentId.HasValue && nodeSet.Contains(parentId.Value) && parentId.Value != id)
                    {
                        childCount[parentId.Value]++;
                    }
                }
            }

            var queue = new Queue<int>();
            foreach (var id in uniqueNodeIds)
            {
                if (childCount[id] == 0)
                {
                    queue.Enqueue(id);
                }
            }

            var ordered = new List<int>(uniqueNodeIds.Count);
            var processed = new HashSet<int>(uniqueNodeIds.Count);

            while (queue.Count > 0)
            {
                int currentId = queue.Dequeue();
                if (!processed.Add(currentId)) continue;

                ordered.Add(currentId);

                if (parentById.TryGetValue(currentId, out var pId) && pId.HasValue && nodeSet.Contains(pId.Value) && pId.Value != currentId)
                {
                    childCount[pId.Value]--;
                    if (childCount[pId.Value] == 0)
                    {
                        queue.Enqueue(pId.Value);
                    }
                }
            }

            if (ordered.Count < uniqueNodeIds.Count)
            {
                foreach (var id in uniqueNodeIds)
                {
                    if (processed.Add(id))
                    {
                        ordered.Add(id);
                    }
                }
            }

            return ordered;
        }

        /// <summary>
        /// Получает порцию сообщений Telegram и их каналов, ожидающих перманентного удаления.
        /// Исключает сообщения, которые всё ещё требуются как источники в очереди фонового форвардинга (pending_virtual_forwards).
        /// </summary>
        public List<(int MessageId, long ChannelId)> GetPendingDeletions(int limit = 100)
        {
            var result = new List<(int MessageId, long ChannelId)>();
            using (var connection = _dbManager.GetConnection())
            {
                var protectedByChannel = new HashSet<(int MessageId, long ChannelId)>();
                var protectedMsgIds = new HashSet<int>();

                using (var vfwdCmd = connection.CreateCommand())
                {
                    vfwdCmd.CommandText = "SELECT source_message_id, source_preview_message_id, source_channel_id, source_parts_json FROM pending_virtual_forwards;";
                    using var vReader = vfwdCmd.ExecuteReader();
                    while (vReader.Read())
                    {
                        int srcMsgId = vReader.GetInt32(0);
                        int? srcPrevId = vReader.IsDBNull(1) ? (int?)null : vReader.GetInt32(1);
                        long srcChId = vReader.GetInt64(2);
                        string? partsJson = vReader.IsDBNull(3) ? null : vReader.GetString(3);

                        if (srcMsgId > 0)
                        {
                            protectedMsgIds.Add(srcMsgId);
                            if (srcChId != 0) protectedByChannel.Add((srcMsgId, srcChId));
                        }
                        if (srcPrevId.HasValue && srcPrevId.Value > 0)
                        {
                            protectedMsgIds.Add(srcPrevId.Value);
                            if (srcChId != 0) protectedByChannel.Add((srcPrevId.Value, srcChId));
                        }
                        if (!string.IsNullOrWhiteSpace(partsJson))
                        {
                            try
                            {
                                var parts = JsonSerializer.Deserialize<List<VirtualForwardPartSnapshot>>(partsJson);
                                if (parts != null)
                                {
                                    foreach (var p in parts)
                                    {
                                        if (p.TgMessageId > 0)
                                        {
                                            protectedMsgIds.Add(p.TgMessageId);
                                            long pCh = p.TgChannelId != 0 ? p.TgChannelId : srcChId;
                                            if (pCh != 0) protectedByChannel.Add((p.TgMessageId, pCh));
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }

                using (var command = connection.CreateCommand())
                {
                    if (protectedMsgIds.Count == 0)
                    {
                        command.CommandText = "SELECT DISTINCT tg_message_id, channel_id FROM pending_deletions LIMIT @limit;";
                        command.Parameters.AddWithValue("@limit", limit);
                    }
                    else
                    {
                        command.CommandText = "SELECT DISTINCT tg_message_id, channel_id FROM pending_deletions;";
                    }

                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            int msgId = reader.GetInt32(0);
                            long chId = reader.GetInt64(1);

                            if (protectedMsgIds.Count > 0)
                            {
                                bool isProtected = chId == 0
                                    ? protectedMsgIds.Contains(msgId)
                                    : (protectedByChannel.Contains((msgId, chId)) || protectedMsgIds.Contains(msgId) && !protectedByChannel.Any(x => x.MessageId == msgId));
                                if (isProtected)
                                {
                                    continue;
                                }
                            }

                            result.Add((msgId, chId));
                            if (result.Count >= limit)
                            {
                                break;
                            }
                        }
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Удаляет успешно очищенные ID сообщений из таблицы очереди pending_deletions
        /// </summary>
        public void RemovePendingDeletions(List<int> tgMessageIds)
        {
            if (tgMessageIds == null || tgMessageIds.Count == 0) return;
            using (var connection = _dbManager.GetConnection())
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    using (var command = connection.CreateCommand())
                    {
                        command.Transaction = transaction;
                        command.CommandText = "DELETE FROM pending_deletions WHERE tg_message_id = @msgId;";
                        var param = command.Parameters.Add("@msgId", SqliteType.Integer);
                        foreach (var id in tgMessageIds)
                        {
                            param.Value = id;
                            command.ExecuteNonQuery();
                        }
                    }
                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }

        /// <summary>
        /// Удаляет все ожидающие записи из очереди pending_deletions для уничтоженного канала
        /// </summary>
        public int RemovePendingDeletionsForChannel(long channelId)
        {
            if (channelId == 0) return 0;
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM pending_deletions WHERE channel_id = @channelId;";
                command.Parameters.AddWithValue("@channelId", channelId);
                return command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Помещает сообщения Telegram в персистентную очередь удаления без удаления узлов из таблицы nodes
        /// (например, для очистки осиротевших сообщений после пакетного форвардинга или миграции).
        /// </summary>
        public void EnqueuePendingMessageDeletions(IEnumerable<(int MessageId, long ChannelId)> items)
        {
            var uniqueItems = items?
                .Where(x => x.MessageId > 0)
                .Distinct()
                .ToList();
            if (uniqueItems == null || uniqueItems.Count == 0) return;

            using var connection = _dbManager.GetConnection();
            using var transaction = connection.BeginTransaction();
            try
            {
                using var insertCmd = connection.CreateCommand();
                insertCmd.Transaction = transaction;
                insertCmd.CommandText = "INSERT INTO pending_deletions (tg_message_id, channel_id) VALUES (@msgId, @channelId);";
                var msgParam = insertCmd.Parameters.Add("@msgId", SqliteType.Integer);
                var chParam = insertCmd.Parameters.Add("@channelId", SqliteType.Integer);

                foreach (var item in uniqueItems)
                {
                    msgParam.Value = item.MessageId;
                    chParam.Value = item.ChannelId;
                    insertCmd.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        /// <summary>
        /// Перемещение / Переименование
        /// </summary>
        public void MoveNode(int nodeId, int newParentId, string newName, bool skipCaptionQueue = false)
        {
            bool wasInTrash = IsNodeInTrash(nodeId);
            bool isTrash = IsNodeInTrash(newParentId);
            int inTrashVal = isTrash ? 1 : 0;

            List<Node>? preTrashCaptionFiles = null;
            if (isTrash)
            {
                var preMoveFiles = new List<Node>();
                GetFilesRecursive(nodeId, preMoveFiles);
                preTrashCaptionFiles = preMoveFiles.Where(f => GetEffectiveCaptionsEnabled(f.ParentId)).ToList();
            }

            using (var connection = _dbManager.GetConnection())
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    using (var command = connection.CreateCommand())
                    {
                        command.Transaction = transaction;
                        command.CommandText = "UPDATE nodes SET parent_id = @newParentId, name = @newName, in_trash = @inTrash WHERE id = @nodeId;";
                        command.Parameters.AddWithValue("@newParentId", newParentId);
                        command.Parameters.AddWithValue("@newName", newName);
                        command.Parameters.AddWithValue("@inTrash", inTrashVal);
                        command.Parameters.AddWithValue("@nodeId", nodeId);
                        command.ExecuteNonQuery();
                    }

                    // Если перемещение связано с корзиной (.Trash), рекурсивно обновляем флаг in_trash для всех потомков без затирания дат модификации
                    if (isTrash || wasInTrash)
                    {
                        UpdateChildrenTrashStateRecursive(connection, transaction, nodeId, inTrashVal);
                    }

                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }

            // Ставим в стойкую очередь SQLite только те файлы перемещаемого/переименовываемого поддерева, для которых подписи включены
            if (isTrash)
            {
                if (preTrashCaptionFiles != null && preTrashCaptionFiles.Count > 0)
                {
                    EnqueueCaptionUpdatesForFiles(preTrashCaptionFiles);
                }
            }
            else if (!skipCaptionQueue)
            {
                EnqueueCaptionUpdatesForSubtreeIfEnabled(nodeId);
            }
            NotifyNodeChanged();
        }

        private void UpdateChildrenTrashStateRecursive(SqliteConnection connection, SqliteTransaction transaction, int parentId, int inTrashVal)
        {
            var childIds = new List<(int Id, bool IsDir)>();
            using (var selectCmd = connection.CreateCommand())
            {
                selectCmd.Transaction = transaction;
                selectCmd.CommandText = "SELECT id, is_dir FROM nodes WHERE parent_id = @parentId;";
                selectCmd.Parameters.AddWithValue("@parentId", parentId);
                using (var reader = selectCmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        childIds.Add((reader.GetInt32(0), reader.GetInt32(1) == 1));
                    }
                }
            }

            if (childIds.Count == 0) return;

            using (var updateCmd = connection.CreateCommand())
            {
                updateCmd.Transaction = transaction;
                updateCmd.CommandText = "UPDATE nodes SET in_trash = @inTrash WHERE parent_id = @parentId AND in_trash != @inTrash;";
                updateCmd.Parameters.AddWithValue("@inTrash", inTrashVal);
                updateCmd.Parameters.AddWithValue("@parentId", parentId);
                updateCmd.ExecuteNonQuery();
            }

            foreach (var child in childIds)
            {
                if (child.IsDir)
                {
                    UpdateChildrenTrashStateRecursive(connection, transaction, child.Id, inTrashVal);
                }
            }
        }

        /// <summary>
        /// Обновляет временные метки узла (updated_at и created_at)
        /// </summary>
        public bool UpdateNodeTimestamps(int nodeId, DateTime? modifiedTime, DateTime? creationTime = null)
        {
            if (!modifiedTime.HasValue && !creationTime.HasValue) return false;

            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                var setClauses = new List<string>();
                if (modifiedTime.HasValue)
                {
                    setClauses.Add("updated_at = @updatedAt");
                    command.Parameters.AddWithValue("@updatedAt", FormatDateTime(modifiedTime.Value));
                }
                if (creationTime.HasValue)
                {
                    setClauses.Add("created_at = @createdAt");
                    command.Parameters.AddWithValue("@createdAt", FormatDateTime(creationTime.Value));
                }

                command.CommandText = $"UPDATE nodes SET {string.Join(", ", setClauses)} WHERE id = @nodeId;";
                command.Parameters.AddWithValue("@nodeId", nodeId);
                return command.ExecuteNonQuery() > 0;
            }
        }

        /// <summary>
        /// Обновляет битовую маску Windows FileAttributes узла (file_attributes).
        /// </summary>
        public bool UpdateNodeFileAttributes(int nodeId, int fileAttributes)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE nodes SET file_attributes = @fileAttributes WHERE id = @nodeId;";
                command.Parameters.AddWithValue("@fileAttributes", fileAttributes);
                command.Parameters.AddWithValue("@nodeId", nodeId);
                return command.ExecuteNonQuery() > 0;
            }
        }

        /// <summary>
        /// Вычисляет эффективный ID Telegram-канала для узла по иерархии родительских папок.
        /// Поднимается от parentId вверх к корню и возвращает первый найденный tg_channel_id.
        /// Если кастомный канал не найден, возвращает ID основного (Primary) канала.
        /// </summary>
        public long? GetEffectiveChannelId(int? parentId)
        {
            if (!parentId.HasValue || parentId.Value <= 0)
            {
                return GetPrimaryTelegramChannel()?.ChannelId;
            }

            using (var connection = _dbManager.GetConnection())
            {
                int currentId = parentId.Value;
                while (currentId > 0)
                {
                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.CommandText = "SELECT parent_id, tg_channel_id FROM nodes WHERE id = @id LIMIT 1;";
                        cmd.Parameters.AddWithValue("@id", currentId);
                        using (var reader = cmd.ExecuteReader())
                        {
                            if (!reader.Read()) break;
                            if (!reader.IsDBNull(reader.GetOrdinal("tg_channel_id")))
                            {
                                long chId = Convert.ToInt64(reader["tg_channel_id"]);
                                if (chId != 0) return chId;
                            }
                            if (reader.IsDBNull(reader.GetOrdinal("parent_id"))) break;
                            currentId = Convert.ToInt32(reader["parent_id"]);
                        }
                    }
                }
            }

            return GetPrimaryTelegramChannel()?.ChannelId;
        }

        /// <summary>
        /// Возвращает tg_channel_id для файла по его tg_message_id (или tg_preview_message_id).
        /// Позволяет точно знать, в каком канале лежит сообщение Telegram.
        /// </summary>
        public long? GetChannelIdByTgMessageId(int messageId)
        {
            if (messageId <= 0) return null;
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT tg_channel_id FROM nodes WHERE tg_message_id = @msgId OR tg_preview_message_id = @msgId LIMIT 1;";
                command.Parameters.AddWithValue("@msgId", messageId);
                var result = command.ExecuteScalar();
                if (result != null && result != DBNull.Value)
                {
                    long chId = Convert.ToInt64(result);
                    if (chId != 0) return chId;
                }
            }
            return GetPrimaryTelegramChannel()?.ChannelId;
        }

        /// <summary>
        /// Привязывает папку к указанному Telegram-каналу.
        /// </summary>
        public void SetFolderChannelId(int folderNodeId, long? channelId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE nodes SET tg_channel_id = @channelId, updated_at = CURRENT_TIMESTAMP WHERE id = @folderNodeId;";
                command.Parameters.AddWithValue("@channelId", (object?)channelId ?? DBNull.Value);
                command.Parameters.AddWithValue("@folderNodeId", folderNodeId);
                command.ExecuteNonQuery();
            }
            NotifyNodeChanged();
        }

        /// <summary>
        /// Возвращает эффективный статус создания фото-превью для галереи Telegram (по умолчанию false).
        /// Идёт вверх от parentId к корню: 1 = разрешено, 0 = исключение/запрещено, NULL = наследовать.
        /// </summary>
        public bool GetEffectivePhotoPreviewEnabled(int? parentId)
        {
            return GetEffectiveFolderRule(parentId, "photo_preview_mode", defaultValue: false);
        }

        /// <summary>
        /// Возвращает эффективный статус создания текстовых подписей в Telegram (по умолчанию false).
        /// Идёт вверх от parentId к корню: 1 = разрешено, 0 = исключение/запрещено, NULL = наследовать.
        /// </summary>
        public bool GetEffectiveCaptionsEnabled(int? parentId)
        {
            return GetEffectiveFolderRule(parentId, "caption_mode", defaultValue: false);
        }

        private bool GetEffectiveFolderRule(int? folderOrParentId, string columnName, bool defaultValue)
        {
            if (!folderOrParentId.HasValue || folderOrParentId.Value <= 0)
            {
                return defaultValue;
            }

            using (var connection = _dbManager.GetConnection())
            {
                int currentId = folderOrParentId.Value;
                var visited = new HashSet<int>();
                while (currentId > 0 && visited.Add(currentId))
                {
                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.CommandText = $"SELECT parent_id, {columnName} FROM nodes WHERE id = @id LIMIT 1;";
                        cmd.Parameters.AddWithValue("@id", currentId);
                        using (var reader = cmd.ExecuteReader())
                        {
                            if (!reader.Read()) break;
                            if (!reader.IsDBNull(1))
                            {
                                int mode = Convert.ToInt32(reader[1]);
                                return mode == 1;
                            }
                            if (reader.IsDBNull(0)) break;
                            currentId = Convert.ToInt32(reader[0]);
                        }
                    }
                }
            }

            return defaultValue;
        }

        /// <summary>
        /// Устанавливает явное правило фото-превью для папки (1 = разрешено, 0 = исключение, null = наследовать).
        /// </summary>
        public void SetFolderPhotoPreviewMode(int folderNodeId, int? mode)
        {
            SetFolderRuleMode(folderNodeId, "photo_preview_mode", mode);
        }

        /// <summary>
        /// Устанавливает явное правило подписей Telegram для папки (1 = разрешено, 0 = исключение, null = наследовать).
        /// </summary>
        public void SetFolderCaptionMode(int folderNodeId, int? mode)
        {
            SetFolderRuleMode(folderNodeId, "caption_mode", mode);
        }

        private void SetFolderRuleMode(int folderNodeId, string columnName, int? mode)
        {
            if (mode.HasValue && mode.Value != 0 && mode.Value != 1)
            {
                throw new ArgumentOutOfRangeException(nameof(mode), "Режим правила должен быть null, 0 или 1.");
            }

            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"UPDATE nodes SET {columnName} = @mode, updated_at = CURRENT_TIMESTAMP WHERE id = @folderNodeId AND is_dir = 1;";
                command.Parameters.AddWithValue("@mode", (object?)mode ?? DBNull.Value);
                command.Parameters.AddWithValue("@folderNodeId", folderNodeId);
                command.ExecuteNonQuery();
            }
            NotifyNodeChanged();
        }

        /// <summary>
        /// Возвращает список всех активных папок, привязанных к отдельным каналам Telegram (включая вложенные).
        /// </summary>
        public List<BoundFolderInfo> GetBoundChannelFolders()
        {
            long primaryChannelId = GetPrimaryTelegramChannel()?.ChannelId ?? 0;
            var allDirs = LoadActiveDirectoriesMap();
            var channelTitles = GetTelegramChannels().ToDictionary(c => c.ChannelId, c => c.Title);
            var result = new List<BoundFolderInfo>();

            foreach (var dir in allDirs.Values)
            {
                if (!dir.TgChannelId.HasValue || dir.TgChannelId.Value == 0) continue;
                if (primaryChannelId != 0 && dir.TgChannelId.Value == primaryChannelId) continue;

                string fullPath = BuildFullPathFromMap(dir.Id, allDirs);
                if (IsPathInsideTrash(fullPath)) continue;

                long chId = dir.TgChannelId.Value;
                string chTitle = channelTitles.TryGetValue(chId, out var t) ? t : $"Канал {chId}";
                result.Add(new BoundFolderInfo
                {
                    NodeId = dir.Id,
                    Name = dir.Name,
                    FullPath = fullPath,
                    ChannelId = chId,
                    ChannelTitle = chTitle
                });
            }

            return result
                .OrderBy(x => x.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Возвращает папки с явно заданным правилом фото-превью (1 = разрешено, 0 = исключение).
        /// </summary>
        public List<FolderRuleItem> GetFoldersWithExplicitPhotoPreviewMode()
        {
            return GetFoldersWithExplicitRule(d => d.PhotoPreviewMode);
        }

        /// <summary>
        /// Возвращает папки с явно заданным правилом подписей в Telegram (1 = разрешено, 0 = исключение).
        /// </summary>
        public List<FolderRuleItem> GetFoldersWithExplicitCaptionMode()
        {
            return GetFoldersWithExplicitRule(d => d.CaptionMode);
        }

        private List<FolderRuleItem> GetFoldersWithExplicitRule(Func<DirRow, int?> selector)
        {
            var allDirs = LoadActiveDirectoriesMap();
            var result = new List<FolderRuleItem>();

            foreach (var dir in allDirs.Values)
            {
                int? mode = selector(dir);
                if (!mode.HasValue) continue;

                string fullPath = BuildFullPathFromMap(dir.Id, allDirs);
                if (IsPathInsideTrash(fullPath)) continue;

                result.Add(new FolderRuleItem
                {
                    NodeId = dir.Id,
                    Name = dir.Name,
                    FullPath = fullPath,
                    Mode = mode.Value
                });
            }

            return result
                .OrderBy(x => x.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Возвращает дерево всех активных папок виртуального диска (без .Trash) с вычисленными эффективными правилами.
        /// </summary>
        public List<FolderTreeNodeInfo> GetActiveFolderTree()
        {
            long primaryChannelId = GetPrimaryTelegramChannel()?.ChannelId ?? 0;
            var allDirs = LoadActiveDirectoriesMap();
            var channelTitles = GetTelegramChannels().ToDictionary(c => c.ChannelId, c => c.Title);
            var result = new List<FolderTreeNodeInfo>();

            foreach (var dir in allDirs.Values)
            {
                string fullPath = BuildFullPathFromMap(dir.Id, allDirs);
                if (IsPathInsideTrash(fullPath)) continue;

                bool isCustomBound = dir.TgChannelId.HasValue && dir.TgChannelId.Value != 0 &&
                                     (primaryChannelId == 0 || dir.TgChannelId.Value != primaryChannelId);
                string? chTitle = isCustomBound && channelTitles.TryGetValue(dir.TgChannelId!.Value, out var t) ? t : null;

                result.Add(new FolderTreeNodeInfo
                {
                    Id = dir.Id,
                    ParentId = dir.ParentId,
                    Name = dir.Name,
                    FullPath = fullPath,
                    TgChannelId = dir.TgChannelId,
                    IsCustomBoundChannel = isCustomBound,
                    ChannelTitle = chTitle,
                    PhotoPreviewMode = dir.PhotoPreviewMode,
                    CaptionMode = dir.CaptionMode,
                    EffectivePhotoPreview = ResolveRuleFromMap(dir.Id, allDirs, d => d.PhotoPreviewMode),
                    EffectiveCaption = ResolveRuleFromMap(dir.Id, allDirs, d => d.CaptionMode)
                });
            }

            return result
                .OrderBy(x => x.ParentId.HasValue ? 1 : 0)
                .ThenBy(x => x.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private sealed class DirRow
        {
            public int Id { get; init; }
            public int? ParentId { get; init; }
            public string Name { get; init; } = string.Empty;
            public long? TgChannelId { get; init; }
            public int? PhotoPreviewMode { get; init; }
            public int? CaptionMode { get; init; }
        }

        private Dictionary<int, DirRow> LoadActiveDirectoriesMap()
        {
            var dict = new Dictionary<int, DirRow>();
            using var connection = _dbManager.GetConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT id, parent_id, name, tg_channel_id, photo_preview_mode, caption_mode FROM nodes WHERE is_dir = 1 AND in_trash = 0;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                int id = reader.GetInt32(0);
                dict[id] = new DirRow
                {
                    Id = id,
                    ParentId = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    Name = reader.GetString(2),
                    TgChannelId = reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    PhotoPreviewMode = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    CaptionMode = reader.IsDBNull(5) ? null : reader.GetInt32(5)
                };
            }
            return dict;
        }

        private static string BuildFullPathFromMap(int dirId, Dictionary<int, DirRow> allDirs)
        {
            var segments = new Stack<string>();
            var visited = new HashSet<int>();
            int? currentId = dirId;
            while (currentId.HasValue && visited.Add(currentId.Value) && allDirs.TryGetValue(currentId.Value, out var row))
            {
                if (!row.ParentId.HasValue)
                {
                    // Root
                    break;
                }
                segments.Push(row.Name);
                currentId = row.ParentId;
            }
            return segments.Count == 0 ? "/" : "/" + string.Join("/", segments);
        }

        private static bool ResolveRuleFromMap(int dirId, Dictionary<int, DirRow> allDirs, Func<DirRow, int?> selector)
        {
            var visited = new HashSet<int>();
            int? currentId = dirId;
            while (currentId.HasValue && visited.Add(currentId.Value) && allDirs.TryGetValue(currentId.Value, out var row))
            {
                int? mode = selector(row);
                if (mode.HasValue) return mode.Value == 1;
                currentId = row.ParentId;
            }
            return false;
        }

        private static bool IsPathInsideTrash(string fullPath)
        {
            return fullPath.Equals("/.Trash", StringComparison.OrdinalIgnoreCase) ||
                   fullPath.StartsWith("/.Trash/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Проверяет, осталась ли в базе хотя бы одна папка или файл с данным tg_channel_id.
        /// </summary>
        public bool HasActiveNodesForChannel(long channelId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM nodes WHERE tg_channel_id = @channelId LIMIT 1;";
                command.Parameters.AddWithValue("@channelId", channelId);
                long count = Convert.ToInt64(command.ExecuteScalar() ?? 0);
                return count > 0;
            }
        }

        /// <summary>
        /// Возвращает общее количество узлов в базе данных, привязанных к данному каналу.
        /// </summary>
        public int GetNodeCountForChannel(long channelId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM nodes WHERE tg_channel_id = @channelId;";
                command.Parameters.AddWithValue("@channelId", channelId);
                return Convert.ToInt32(command.ExecuteScalar() ?? 0);
            }
        }

        /// <summary>
        /// Удаляет запись о канале из базы данных.
        /// </summary>
        public void DeleteTelegramChannel(long channelId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM telegram_channels WHERE channel_id = @channelId;";
                command.Parameters.AddWithValue("@channelId", channelId);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Создание или перезапись файла с поддержкой версионирования, локального inline_data для микрофайлов, частей файла (parts) и сохранения оригинальных дат
        /// </summary>
        public int CreateOrUpdateFile(int parentId, string name, long size, int? tgMessageId, int? tgPreviewMessageId = null, byte[]? inlineData = null, DateTime? lastModified = null, DateTime? creationDate = null, long? tgChannelId = null, IEnumerable<NodePart>? parts = null, int fileAttributes = 0)
        {
            long? effectiveTgChannelId = (tgChannelId.HasValue && tgChannelId.Value != 0) 
                ? tgChannelId.Value 
                : GetEffectiveChannelId(parentId);

            int targetNodeId = 0;

            using (var connection = _dbManager.GetConnection())
            {
                Node? existingNode = null;
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT * FROM nodes WHERE parent_id = @parentId AND name = @name AND in_trash = 0 LIMIT 1;";
                    command.Parameters.AddWithValue("@parentId", parentId);
                    command.Parameters.AddWithValue("@name", name);
                    existingNode = ReadNode(command);
                }

                if (existingNode != null)
                {
                    // Проверяем: если это файл-заглушка от Проводника (еще не привязан tg_message_id и нет inline_data),
                    // то это не предыдущая версия для корзины, а наполнение только что созданного узла (включая виртуальные копии и SetAllocationSize)!
                    if (existingNode.TgMessageId == null && existingNode.InlineData == null)
                    {
                        using (var updateCmd = connection.CreateCommand())
                        {
                            string updateSql = @"
                                UPDATE nodes SET
                                    size = @size,
                                    tg_message_id = @tgMessageId,
                                    tg_preview_message_id = @tgPreviewMessageId,
                                    tg_channel_id = @tgChannelId,
                                    inline_data = @inlineData,
                                    file_attributes = @fileAttributes,
                                    updated_at = " + (lastModified.HasValue ? "@updatedAt" : "CURRENT_TIMESTAMP") +
                                    (creationDate.HasValue ? ", created_at = @createdAt" : "") + @"
                                WHERE id = @nodeId;";

                            updateCmd.CommandText = updateSql;
                            updateCmd.Parameters.AddWithValue("@size", size);
                            updateCmd.Parameters.AddWithValue("@tgMessageId", (object?)tgMessageId ?? DBNull.Value);
                            updateCmd.Parameters.AddWithValue("@tgPreviewMessageId", (object?)tgPreviewMessageId ?? DBNull.Value);
                            updateCmd.Parameters.AddWithValue("@tgChannelId", (object?)effectiveTgChannelId ?? DBNull.Value);
                            updateCmd.Parameters.AddWithValue("@inlineData", (object?)inlineData ?? DBNull.Value);
                            updateCmd.Parameters.AddWithValue("@fileAttributes", fileAttributes);
                            updateCmd.Parameters.AddWithValue("@nodeId", existingNode.Id);
                            if (lastModified.HasValue)
                            {
                                updateCmd.Parameters.AddWithValue("@updatedAt", FormatDateTime(lastModified.Value));
                            }
                            if (creationDate.HasValue)
                            {
                                updateCmd.Parameters.AddWithValue("@createdAt", FormatDateTime(creationDate.Value));
                            }
                            updateCmd.ExecuteNonQuery();
                        }
                        targetNodeId = existingNode.Id;
                        if (parts != null)
                        {
                            SaveNodePartsInternal(connection, targetNodeId, parts);
                        }
                        NotifyNodeChanged();
                        return targetNodeId;
                    }

                    // Версионирование: Отправляем старый в корзину, создаем новый с версией + 1
                    int targetTrashParentId = EnsureTrashHierarchyForParent(parentId);
                    string oldPathWithVersion = GetNodeFullPathWithVersion(existingNode.Id);
                    bool captionsEnabledForParent = GetEffectiveCaptionsEnabled(parentId);

                    using (var transaction = connection.BeginTransaction())
                    {
                        var oldParts = new List<NodePart>();
                        using (var partsCmd = connection.CreateCommand())
                        {
                            partsCmd.Transaction = transaction;
                            partsCmd.CommandText = @"
                                SELECT id, node_id, part_index, part_size, tg_message_id, tg_channel_id
                                FROM node_parts
                                WHERE node_id = @nodeId
                                ORDER BY part_index ASC;";
                            partsCmd.Parameters.AddWithValue("@nodeId", existingNode.Id);
                            using var reader = partsCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                oldParts.Add(new NodePart
                                {
                                    Id = reader.GetInt32(0),
                                    NodeId = reader.GetInt32(1),
                                    PartIndex = reader.GetInt32(2),
                                    PartSize = reader.GetInt64(3),
                                    TgMessageId = reader.GetInt32(4),
                                    TgChannelId = reader.GetInt64(5)
                                });
                            }
                        }

                        using (var updateCmd = connection.CreateCommand())
                        {
                            updateCmd.Transaction = transaction;
                            // Имя в корзине делаем с пометкой версии, чтобы избежать коллизий
                            string trashName;
                            if (existingNode.IsDir)
                            {
                                trashName = $"{existingNode.Name}_v{existingNode.Version}";
                            }
                            else
                            {
                                string ext = System.IO.Path.GetExtension(existingNode.Name);
                                string nameWithoutExt = System.IO.Path.GetFileNameWithoutExtension(existingNode.Name);
                                trashName = $"{nameWithoutExt}_v{existingNode.Version}{ext}";
                            }
                            AppLogger.Info("Database", $"[CreateOrUpdateFile] Версионирование файла '{name}' (ID {existingNode.Id}): предыдущая версия v{existingNode.Version} отправлена в корзину под именем '{trashName}' (trashParentId={targetTrashParentId}, TgMessageId={existingNode.TgMessageId?.ToString() ?? "NULL"}).");
                            updateCmd.CommandText = "UPDATE nodes SET in_trash = 1, parent_id = @trashId, name = @trashName WHERE id = @nodeId;";
                            updateCmd.Parameters.AddWithValue("@trashId", targetTrashParentId);
                            updateCmd.Parameters.AddWithValue("@trashName", trashName);
                            updateCmd.Parameters.AddWithValue("@nodeId", existingNode.Id);
                            updateCmd.ExecuteNonQuery();
                        }

                        using (var insertCmd = connection.CreateCommand())
                        {
                            insertCmd.Transaction = transaction;
                            insertCmd.CommandText = @"
                                INSERT INTO nodes (
                                    parent_id, original_node_id, name, is_dir, version, in_trash,
                                    tg_message_id, tg_preview_message_id, tg_channel_id, size, created_at, updated_at, inline_data, file_attributes
                                ) VALUES (
                                    @parentId, @originalId, @name, 0, @version, 0,
                                    @tgMessageId, @tgPreviewMessageId, @tgChannelId, @size, @createdAt, @updatedAt, @inlineData, @fileAttributes
                                ); SELECT last_insert_rowid();";
                            insertCmd.Parameters.AddWithValue("@parentId", parentId);
                            insertCmd.Parameters.AddWithValue("@name", name);
                            insertCmd.Parameters.AddWithValue("@size", size);
                            insertCmd.Parameters.AddWithValue("@version", existingNode.Version + 1);
                            insertCmd.Parameters.AddWithValue("@originalId", existingNode.Id);
                            insertCmd.Parameters.AddWithValue("@tgMessageId", (object?)tgMessageId ?? DBNull.Value);
                            insertCmd.Parameters.AddWithValue("@tgPreviewMessageId", (object?)tgPreviewMessageId ?? DBNull.Value);
                            insertCmd.Parameters.AddWithValue("@tgChannelId", (object?)effectiveTgChannelId ?? DBNull.Value);
                            insertCmd.Parameters.AddWithValue("@inlineData", (object?)inlineData ?? DBNull.Value);
                            insertCmd.Parameters.AddWithValue("@fileAttributes", fileAttributes);
                            insertCmd.Parameters.AddWithValue("@createdAt", creationDate.HasValue 
                                ? FormatDateTime(creationDate.Value) 
                                : FormatDateTime(DateTime.UtcNow));
                            insertCmd.Parameters.AddWithValue("@updatedAt", lastModified.HasValue 
                                ? FormatDateTime(lastModified.Value) 
                                : FormatDateTime(DateTime.UtcNow));
                            
                            object? scalar = insertCmd.ExecuteScalar();
                            targetNodeId = scalar != null && scalar != DBNull.Value ? Convert.ToInt32(scalar) : 0;
                        }

                        if (parts != null && targetNodeId > 0)
                        {
                            SaveNodePartsInternal(connection, targetNodeId, parts, transaction);
                        }

                        // Старая версия отправляется в корзину: обновляем её подпись в Telegram на #trash (мастер, дочерние части и фото-превью),
                        // но только если для папки включены текстовые подписи в Telegram.
                        long? existingEffectiveChannelId = existingNode.TgChannelId ?? effectiveTgChannelId;

                        if (captionsEnabledForParent && existingNode.TgMessageId.HasValue && existingNode.TgMessageId.Value > 1)
                        {
                            string masterTrashPath = oldPathWithVersion;
                            if (oldParts.Count > 1)
                            {
                                long oldTotalSize = existingNode.Size > 0 ? existingNode.Size : oldParts.Sum(p => p.PartSize);
                                double oldTotalGb = (double)oldTotalSize / (1024.0 * 1024.0 * 1024.0);
                                masterTrashPath = $"{oldPathWithVersion} [Часть 1 из {oldParts.Count}, total={oldTotalGb:F2} ГБ]";
                            }
                            string trashCaption = FormatTelegramCaption(masterTrashPath, existingNode.TgMessageId.Value, isLatest: false);
                            using (var captionCmd = connection.CreateCommand())
                            {
                                captionCmd.Transaction = transaction;
                                captionCmd.CommandText = @"
                                    INSERT INTO pending_caption_updates (node_id, tg_message_id, new_caption, channel_id)
                                    VALUES (@nodeId, @tgMessageId, @newCaption, @channelId)
                                    ON CONFLICT(channel_id, tg_message_id) DO UPDATE SET
                                        node_id = excluded.node_id,
                                        new_caption = excluded.new_caption,
                                        status = 0;
                                ";
                                captionCmd.Parameters.AddWithValue("@nodeId", existingNode.Id);
                                captionCmd.Parameters.AddWithValue("@tgMessageId", existingNode.TgMessageId.Value);
                                captionCmd.Parameters.AddWithValue("@newCaption", trashCaption);
                                captionCmd.Parameters.AddWithValue("@channelId", existingEffectiveChannelId ?? 0L);
                                captionCmd.ExecuteNonQuery();
                            }
                        }

                        if (captionsEnabledForParent && oldParts.Count > 1)
                        {
                            foreach (var part in oldParts.Where(p => p.PartIndex > 0))
                            {
                                if (part.TgMessageId <= 1) continue;
                                int partDisplayNum = part.PartIndex + 1;
                                string childTrashCaption = $"🗑️ ↳ {oldPathWithVersion} [Часть {partDisplayNum} из {oldParts.Count}]\nID: {part.TgMessageId}\n#trash";
                                long effectivePartChannelId = part.TgChannelId > 0 ? part.TgChannelId : (existingEffectiveChannelId ?? 0L);
                                using (var captionCmd = connection.CreateCommand())
                                {
                                    captionCmd.Transaction = transaction;
                                    captionCmd.CommandText = @"
                                        INSERT INTO pending_caption_updates (node_id, tg_message_id, new_caption, channel_id)
                                        VALUES (@nodeId, @tgMessageId, @newCaption, @channelId)
                                        ON CONFLICT(channel_id, tg_message_id) DO UPDATE SET
                                            node_id = excluded.node_id,
                                            new_caption = excluded.new_caption,
                                            status = 0;
                                    ";
                                    captionCmd.Parameters.AddWithValue("@nodeId", existingNode.Id);
                                    captionCmd.Parameters.AddWithValue("@tgMessageId", part.TgMessageId);
                                    captionCmd.Parameters.AddWithValue("@newCaption", childTrashCaption);
                                    captionCmd.Parameters.AddWithValue("@channelId", effectivePartChannelId);
                                    captionCmd.ExecuteNonQuery();
                                }
                            }
                        }

                        if (captionsEnabledForParent && existingNode.TgPreviewMessageId.HasValue && existingNode.TgPreviewMessageId.Value > 1)
                        {
                            string trashPreviewCaption = FormatTelegramCaption(oldPathWithVersion, existingNode.TgPreviewMessageId.Value, isLatest: false);
                            using (var captionCmd = connection.CreateCommand())
                            {
                                captionCmd.Transaction = transaction;
                                captionCmd.CommandText = @"
                                    INSERT INTO pending_caption_updates (node_id, tg_message_id, new_caption, channel_id)
                                    VALUES (@nodeId, @tgMessageId, @newCaption, @channelId)
                                    ON CONFLICT(channel_id, tg_message_id) DO UPDATE SET
                                        node_id = excluded.node_id,
                                        new_caption = excluded.new_caption,
                                        status = 0;
                                ";
                                captionCmd.Parameters.AddWithValue("@nodeId", existingNode.Id);
                                captionCmd.Parameters.AddWithValue("@tgMessageId", existingNode.TgPreviewMessageId.Value);
                                captionCmd.Parameters.AddWithValue("@newCaption", trashPreviewCaption);
                                captionCmd.Parameters.AddWithValue("@channelId", existingEffectiveChannelId ?? 0L);
                                captionCmd.ExecuteNonQuery();
                            }
                        }

                        transaction.Commit();
                    }
                }
                else
                {
                    // Просто создаем новый файл
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText = @"
                            INSERT INTO nodes (
                                parent_id, original_node_id, name, is_dir, version, in_trash,
                                tg_message_id, tg_preview_message_id, tg_channel_id, size, created_at, updated_at, inline_data, file_attributes
                            ) VALUES (
                                @parentId, NULL, @name, 0, 1, 0,
                                @tgMessageId, @tgPreviewMessageId, @tgChannelId, @size, @createdAt, @updatedAt, @inlineData, @fileAttributes
                            ); SELECT last_insert_rowid();";
                        command.Parameters.AddWithValue("@parentId", parentId);
                        command.Parameters.AddWithValue("@name", name);
                        command.Parameters.AddWithValue("@size", size);
                        command.Parameters.AddWithValue("@tgMessageId", (object?)tgMessageId ?? DBNull.Value);
                        command.Parameters.AddWithValue("@tgPreviewMessageId", (object?)tgPreviewMessageId ?? DBNull.Value);
                        command.Parameters.AddWithValue("@tgChannelId", (object?)effectiveTgChannelId ?? DBNull.Value);
                        command.Parameters.AddWithValue("@inlineData", (object?)inlineData ?? DBNull.Value);
                        command.Parameters.AddWithValue("@fileAttributes", fileAttributes);
                        command.Parameters.AddWithValue("@createdAt", creationDate.HasValue 
                            ? FormatDateTime(creationDate.Value) 
                            : FormatDateTime(DateTime.UtcNow));
                        command.Parameters.AddWithValue("@updatedAt", lastModified.HasValue 
                            ? FormatDateTime(lastModified.Value) 
                            : FormatDateTime(DateTime.UtcNow));
                        
                        object? scalar = command.ExecuteScalar();
                        targetNodeId = scalar != null && scalar != DBNull.Value ? Convert.ToInt32(scalar) : 0;
                    }

                    if (parts != null && targetNodeId > 0)
                    {
                        SaveNodePartsInternal(connection, targetNodeId, parts);
                    }
                }
            }
            NotifyNodeChanged();
            return targetNodeId;
        }

        /// <summary>
        /// Обновляет параметры Telegram для узла в базе данных (при миграции/форварде между каналами).
        /// </summary>
        public void UpdateNodeTelegramData(int nodeId, int tgMessageId, int? tgPreviewMessageId, long tgChannelId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
                    UPDATE nodes SET 
                        tg_message_id = @tgMessageId, 
                        tg_preview_message_id = @tgPreviewMessageId, 
                        tg_channel_id = @tgChannelId
                    WHERE id = @nodeId;";
                command.Parameters.AddWithValue("@tgMessageId", tgMessageId);
                command.Parameters.AddWithValue("@tgPreviewMessageId", (object?)tgPreviewMessageId ?? DBNull.Value);
                command.Parameters.AddWithValue("@tgChannelId", tgChannelId);
                command.Parameters.AddWithValue("@nodeId", nodeId);
                command.ExecuteNonQuery();
            }
        }

        private bool TryGetCachedTrashNode(out Node trashNode)
        {
            long gen = _dbManager.DatabaseGeneration;
            lock (_sysCacheLock)
            {
                if (_cachedSysGeneration == gen && _cachedTrashNode != null)
                {
                    trashNode = CloneNode(_cachedTrashNode);
                    return true;
                }
            }
            trashNode = null!;
            return false;
        }

        private void CacheTrashNode(Node trashNode)
        {
            long gen = _dbManager.DatabaseGeneration;
            lock (_sysCacheLock)
            {
                if (_cachedSysGeneration != gen)
                {
                    _cachedRootNode = null;
                    _cachedSysGeneration = gen;
                }
                _cachedTrashNode = CloneNode(trashNode);
            }
        }

        private Node EnsureTrashFolder()
        {
            if (TryGetCachedTrashNode(out var cachedTrash))
            {
                return cachedTrash;
            }

            var root = GetRootNode() ?? throw new InvalidOperationException("Root node not found in database.");
            using (var connection = _dbManager.GetConnection())
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT * FROM nodes WHERE parent_id = @rootId AND name = '.Trash' LIMIT 1;";
                    command.Parameters.AddWithValue("@rootId", root.Id);
                    var trashNode = ReadNode(command);
                    if (trashNode != null)
                    {
                        CacheTrashNode(trashNode);
                        return trashNode;
                    }
                }

                using (var insertCmd = connection.CreateCommand())
                {
                    insertCmd.CommandText = "INSERT INTO nodes (parent_id, name, is_dir) VALUES (@rootId, '.Trash', 1);";
                    insertCmd.Parameters.AddWithValue("@rootId", root.Id);
                    insertCmd.ExecuteNonQuery();
                }

                using (var getCmd = connection.CreateCommand())
                {
                    getCmd.CommandText = "SELECT * FROM nodes WHERE parent_id = @rootId AND name = '.Trash' LIMIT 1;";
                    getCmd.Parameters.AddWithValue("@rootId", root.Id);
                    var created = ReadNode(getCmd) ?? throw new InvalidOperationException("Failed to retrieve created .Trash folder.");
                    CacheTrashNode(created);
                    return created;
                }
            }
        }

        private readonly struct NodeColumnOrdinals
        {
            public readonly int Id;
            public readonly int ParentId;
            public readonly int OriginalNodeId;
            public readonly int Name;
            public readonly int IsDir;
            public readonly int Version;
            public readonly int InTrash;
            public readonly int TgMessageId;
            public readonly int TgPreviewMessageId;
            public readonly int TgChannelId;
            public readonly int Size;
            public readonly int CreatedAt;
            public readonly int UpdatedAt;
            public readonly int InlineData;
            public readonly int FileAttributes;
            public readonly int PhotoPreviewMode;
            public readonly int CaptionMode;

            private NodeColumnOrdinals(SqliteDataReader r)
            {
                Id = r.GetOrdinal("id");
                ParentId = r.GetOrdinal("parent_id");
                OriginalNodeId = r.GetOrdinal("original_node_id");
                Name = r.GetOrdinal("name");
                IsDir = r.GetOrdinal("is_dir");
                Version = r.GetOrdinal("version");
                InTrash = r.GetOrdinal("in_trash");
                TgMessageId = r.GetOrdinal("tg_message_id");
                TgPreviewMessageId = r.GetOrdinal("tg_preview_message_id");
                TgChannelId = r.GetOrdinal("tg_channel_id");
                Size = r.GetOrdinal("size");
                CreatedAt = r.GetOrdinal("created_at");
                UpdatedAt = r.GetOrdinal("updated_at");
                InlineData = r.GetOrdinal("inline_data");
                FileAttributes = r.GetOrdinal("file_attributes");
                PhotoPreviewMode = r.GetOrdinal("photo_preview_mode");
                CaptionMode = r.GetOrdinal("caption_mode");
            }

            public static NodeColumnOrdinals FromReader(SqliteDataReader reader) => new(reader);
        }

        private Node? ReadNode(SqliteCommand command)
        {
            using (var reader = command.ExecuteReader())
            {
                if (reader.Read())
                {
                    var ordinals = NodeColumnOrdinals.FromReader(reader);
                    return MapReaderToNode(reader, in ordinals);
                }
            }
            return null;
        }

        private Node MapReaderToNode(SqliteDataReader reader)
        {
            var ordinals = NodeColumnOrdinals.FromReader(reader);
            return MapReaderToNode(reader, in ordinals);
        }

        private static Node MapReaderToNode(SqliteDataReader reader, in NodeColumnOrdinals o)
        {
            return new Node
            {
                Id = reader.GetInt32(o.Id),
                ParentId = reader.IsDBNull(o.ParentId) ? null : reader.GetInt32(o.ParentId),
                OriginalNodeId = reader.IsDBNull(o.OriginalNodeId) ? null : reader.GetInt32(o.OriginalNodeId),
                Name = reader.IsDBNull(o.Name) ? string.Empty : reader.GetString(o.Name),
                IsDir = reader.GetInt32(o.IsDir) == 1,
                Version = reader.GetInt32(o.Version),
                InTrash = reader.GetInt32(o.InTrash) == 1,
                TgMessageId = reader.IsDBNull(o.TgMessageId) ? null : reader.GetInt32(o.TgMessageId),
                TgPreviewMessageId = reader.IsDBNull(o.TgPreviewMessageId) ? null : reader.GetInt32(o.TgPreviewMessageId),
                TgChannelId = reader.IsDBNull(o.TgChannelId) ? null : reader.GetInt64(o.TgChannelId),
                Size = reader.GetInt64(o.Size),
                CreatedAt = reader.IsDBNull(o.CreatedAt) ? DateTime.UtcNow : ParseDateTimeString(reader.GetString(o.CreatedAt)),
                UpdatedAt = reader.IsDBNull(o.UpdatedAt) ? DateTime.UtcNow : ParseDateTimeString(reader.GetString(o.UpdatedAt)),
                InlineData = reader.IsDBNull(o.InlineData) ? null : (byte[])reader.GetValue(o.InlineData),
                FileAttributes = reader.IsDBNull(o.FileAttributes) ? 0 : reader.GetInt32(o.FileAttributes),
                PhotoPreviewMode = reader.IsDBNull(o.PhotoPreviewMode) ? null : reader.GetInt32(o.PhotoPreviewMode),
                CaptionMode = reader.IsDBNull(o.CaptionMode) ? null : reader.GetInt32(o.CaptionMode)
            };
        }

        private long _cachedUsedBytes = 0;
        private DateTime _usedBytesCacheExpiresAt = DateTime.MinValue;
        private bool _cachedIncludeTrash = true;
        private readonly object _usedBytesLock = new object();

        /// <summary>
        /// Возвращает суммарный объём всех сохраненных файлов в байтах.
        /// </summary>
        public long GetTotalUsedSpaceBytes(bool includeTrash = true)
        {
            lock (_usedBytesLock)
            {
                if (_usedBytesCacheExpiresAt > DateTime.UtcNow && _cachedIncludeTrash == includeTrash)
                {
                    return _cachedUsedBytes;
                }

                using var connection = _dbManager.GetConnection();
                using var command = connection.CreateCommand();
                command.CommandText = @"
                    SELECT COALESCE(SUM(size), 0) 
                    FROM nodes 
                    WHERE is_dir = 0 AND (@includeTrash = 1 OR in_trash = 0);";
                command.Parameters.AddWithValue("@includeTrash", includeTrash ? 1 : 0);

                object? result = command.ExecuteScalar();
                long total = result != null && result != DBNull.Value ? Convert.ToInt64(result) : 0;

                _cachedUsedBytes = total;
                _cachedIncludeTrash = includeTrash;
                _usedBytesCacheExpiresAt = DateTime.UtcNow.AddSeconds(3); // Кэшируем на 3 секунды
                return total;
            }
        }

        /// <summary>
        /// Формирует стандартизированную подпись для сообщения Telegram со статусом, версией, ID сообщения и хэштегом.
        /// Активный файл: 🟢 /Путь/Файл_vN.ext \nID: 1487 \n#latest
        /// Мусор / Старая версия: 🗑️ /Путь/Файл_vN.ext \nID: 1487 \n#trash
        /// </summary>
        public static string FormatTelegramCaption(string fullPathWithVersion, int? messageId, bool isLatest)
        {
            string idLine = messageId.HasValue && messageId.Value > 0 ? $"\nID: {messageId.Value}" : "";
            if (isLatest)
            {
                return $"🟢 {fullPathWithVersion}{idLine}\n#latest";
            }
            else
            {
                return $"🗑️ {fullPathWithVersion}{idLine}\n#trash";
            }
        }

        /// <summary>
        /// Помещает единичное обновление подписи сообщения в очередь pending_caption_updates.
        /// </summary>
        public void EnqueueCaptionUpdate(int nodeId, int tgMessageId, string newCaption, long? channelId = null)
        {
            if (tgMessageId <= 1 || string.IsNullOrEmpty(newCaption)) return;
            long resolvedChannelId = (channelId.HasValue && channelId.Value != 0)
                ? channelId.Value
                : (GetNodeById(nodeId)?.TgChannelId ?? 0L);

            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
                    INSERT INTO pending_caption_updates (node_id, tg_message_id, new_caption, channel_id)
                    VALUES (@nodeId, @tgMessageId, @newCaption, @channelId)
                    ON CONFLICT(channel_id, tg_message_id) DO UPDATE SET
                        node_id = excluded.node_id,
                        new_caption = excluded.new_caption,
                        status = 0;
                ";
                command.Parameters.AddWithValue("@nodeId", nodeId);
                command.Parameters.AddWithValue("@tgMessageId", tgMessageId);
                command.Parameters.AddWithValue("@newCaption", newCaption);
                command.Parameters.AddWithValue("@channelId", resolvedChannelId);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Помещает в стойкую очередь SQLite все файлы указанного поддерева для фонового обновления подписей в Telegram.
        /// Гарантирует устойчивость к выключению ПК или перезапуску приложения.
        /// </summary>
        /// <summary>
        /// Поставить в очередь обновление подписей для конкретного списка файлов.
        /// Обновляет только те сообщения, чей текст в базе данных действительно изменился,
        /// предотвращая спам Telegram и ошибку 400 MESSAGE_NOT_MODIFIED.
        /// </summary>
        public void EnqueueCaptionUpdatesForFiles(List<Node> files)
        {
            if (files == null || files.Count == 0) return;

            using (var connection = _dbManager.GetConnection())
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    int queuedCount = 0;
                    foreach (var file in files)
                    {
                        var freshFile = GetNodeById(file.Id) ?? file;
                        string pathWithVersion = GetNodeFullPathWithVersion(freshFile.Id);

                        var parts = new List<NodePart>();
                        using (var partsCmd = connection.CreateCommand())
                        {
                            partsCmd.Transaction = transaction;
                            partsCmd.CommandText = @"
                                SELECT id, node_id, part_index, part_size, tg_message_id, tg_channel_id 
                                FROM node_parts 
                                WHERE node_id = @nodeId 
                                ORDER BY part_index ASC;";
                            partsCmd.Parameters.AddWithValue("@nodeId", freshFile.Id);
                            using var reader = partsCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                parts.Add(new NodePart
                                {
                                    Id = reader.GetInt32(0),
                                    NodeId = reader.GetInt32(1),
                                    PartIndex = reader.GetInt32(2),
                                    PartSize = reader.GetInt64(3),
                                    TgMessageId = reader.GetInt32(4),
                                    TgChannelId = reader.GetInt64(5)
                                });
                            }
                        }

                        if (freshFile.TgMessageId.HasValue && freshFile.TgMessageId.Value > 1)
                        {
                            string masterPath = pathWithVersion;
                            if (parts.Count > 1)
                            {
                                long totalSize = freshFile.Size > 0 ? freshFile.Size : parts.Sum(p => p.PartSize);
                                double totalGb = (double)totalSize / (1024.0 * 1024.0 * 1024.0);
                                masterPath = $"{pathWithVersion} [Часть 1 из {parts.Count}, total={totalGb:F2} ГБ]";
                            }

                            string newCaption = FormatTelegramCaption(masterPath, freshFile.TgMessageId.Value, !freshFile.InTrash);
                            using (var cmd = connection.CreateCommand())
                            {
                                cmd.Transaction = transaction;
                                cmd.CommandText = @"
                                    INSERT INTO pending_caption_updates (node_id, tg_message_id, new_caption, channel_id)
                                    VALUES (@nodeId, @tgMessageId, @newCaption, @channelId)
                                    ON CONFLICT(channel_id, tg_message_id) DO UPDATE SET
                                        node_id = excluded.node_id,
                                        new_caption = excluded.new_caption,
                                        status = 0
                                    WHERE pending_caption_updates.new_caption != excluded.new_caption;
                                ";
                                cmd.Parameters.AddWithValue("@nodeId", freshFile.Id);
                                cmd.Parameters.AddWithValue("@tgMessageId", freshFile.TgMessageId.Value);
                                cmd.Parameters.AddWithValue("@newCaption", newCaption);
                                cmd.Parameters.AddWithValue("@channelId", freshFile.TgChannelId ?? 0L);
                                int affected = cmd.ExecuteNonQuery();
                                if (affected > 0) queuedCount++;
                            }
                        }

                        // Обновление подписей для дочерних частей составного файла (Часть 2..N)
                        if (parts.Count > 1)
                        {
                            foreach (var part in parts.Where(p => p.PartIndex > 0))
                            {
                                int partDisplayNum = part.PartIndex + 1;
                                string childCaption;
                                if (!freshFile.InTrash)
                                {
                                    childCaption = $"↳ {pathWithVersion} [Часть {partDisplayNum} из {parts.Count}]\nID: {part.TgMessageId}";
                                }
                                else
                                {
                                    childCaption = $"🗑️ ↳ {pathWithVersion} [Часть {partDisplayNum} из {parts.Count}]\nID: {part.TgMessageId}\n#trash";
                                }

                                using (var cmd = connection.CreateCommand())
                                {
                                    cmd.Transaction = transaction;
                                    cmd.CommandText = @"
                                        INSERT INTO pending_caption_updates (node_id, tg_message_id, new_caption, channel_id)
                                        VALUES (@nodeId, @tgMessageId, @newCaption, @channelId)
                                        ON CONFLICT(channel_id, tg_message_id) DO UPDATE SET
                                            node_id = excluded.node_id,
                                            new_caption = excluded.new_caption,
                                            status = 0
                                        WHERE pending_caption_updates.new_caption != excluded.new_caption;
                                    ";
                                    cmd.Parameters.AddWithValue("@nodeId", freshFile.Id);
                                    cmd.Parameters.AddWithValue("@tgMessageId", part.TgMessageId);
                                    cmd.Parameters.AddWithValue("@newCaption", childCaption);
                                    long effectivePartChannelId = part.TgChannelId > 0 ? part.TgChannelId : (freshFile.TgChannelId ?? 0L);
                                    cmd.Parameters.AddWithValue("@channelId", effectivePartChannelId);
                                    int affected = cmd.ExecuteNonQuery();
                                    if (affected > 0) queuedCount++;
                                }
                            }
                        }

                        if (freshFile.TgPreviewMessageId.HasValue && freshFile.TgPreviewMessageId.Value > 1)
                        {
                            string previewCaption = FormatTelegramCaption(pathWithVersion, freshFile.TgPreviewMessageId.Value, !freshFile.InTrash);
                            using (var cmd = connection.CreateCommand())
                            {
                                cmd.Transaction = transaction;
                                cmd.CommandText = @"
                                    INSERT INTO pending_caption_updates (node_id, tg_message_id, new_caption, channel_id)
                                    VALUES (@nodeId, @tgMessageId, @newCaption, @channelId)
                                    ON CONFLICT(channel_id, tg_message_id) DO UPDATE SET
                                        node_id = excluded.node_id,
                                        new_caption = excluded.new_caption,
                                        status = 0
                                    WHERE pending_caption_updates.new_caption != excluded.new_caption;
                                ";
                                cmd.Parameters.AddWithValue("@nodeId", freshFile.Id);
                                cmd.Parameters.AddWithValue("@tgMessageId", freshFile.TgPreviewMessageId.Value);
                                cmd.Parameters.AddWithValue("@newCaption", previewCaption);
                                cmd.Parameters.AddWithValue("@channelId", freshFile.TgChannelId ?? 0L);
                                int affected = cmd.ExecuteNonQuery();
                                if (affected > 0) queuedCount++;
                            }
                        }
                    }

                    transaction.Commit();
                    if (queuedCount > 0)
                    {
                        AppLogger.Info("Database", $"Поставлено в фоновую очередь обновление подписей Telegram для {queuedCount} элементов.");
                    }
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    AppLogger.Warn("Database", $"Ошибка при добавлении подписей в очередь: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Поставить в очередь обновление подписей для всех файлов в поддереве.
        /// </summary>
        public void EnqueueCaptionUpdatesForSubtree(int nodeId)
        {
            var filesToUpdate = new List<Node>();
            GetFilesRecursive(nodeId, filesToUpdate);
            EnqueueCaptionUpdatesForFiles(filesToUpdate);
        }

        /// <summary>
        /// Поставить в очередь обновление подписей только для тех файлов в поддереве,
        /// у которых в целевой папке включено формирование подписей в Telegram.
        /// </summary>
        public void EnqueueCaptionUpdatesForSubtreeIfEnabled(int nodeId)
        {
            EnqueueCaptionUpdatesForSubtreeIfEnabledExcluding(nodeId, excludedNodeIds: null);
        }

        /// <summary>
        /// Поставить в очередь обновление подписей для файлов поддерева (если подписи включены),
        /// исключая файлы, поставленные в очередь миграции каналов (они получат подписи после переноса с новым MessageId).
        /// </summary>
        public void EnqueueCaptionUpdatesForSubtreeIfEnabledExcluding(int nodeId, ISet<int>? excludedNodeIds)
        {
            var filesToUpdate = new List<Node>();
            GetFilesRecursive(nodeId, filesToUpdate);
            var enabledFiles = filesToUpdate
                .Where(f => (excludedNodeIds == null || !excludedNodeIds.Contains(f.Id)) && GetEffectiveCaptionsEnabled(f.ParentId))
                .ToList();
            if (enabledFiles.Count > 0)
            {
                EnqueueCaptionUpdatesForFiles(enabledFiles);
            }
        }

        private void GetFilesRecursive(int parentId, List<Node> result)
        {
            var node = GetNodeById(parentId);
            if (node == null) return;

            if (!node.IsDir)
            {
                result.Add(node);
                return;
            }

            var children = GetChildren(parentId);
            foreach (var child in children)
            {
                if (child.IsDir)
                {
                    GetFilesRecursive(child.Id, result);
                }
                else
                {
                    result.Add(child);
                }
            }
        }

        public PendingCaptionItem? GetNextPendingCaptionUpdate()
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
                    SELECT p.id, p.node_id, p.tg_message_id, p.new_caption, COALESCE(NULLIF(p.channel_id, 0), n.tg_channel_id) as channel_id
                    FROM pending_caption_updates p
                    LEFT JOIN nodes n ON p.node_id = n.id
                    ORDER BY p.id ASC LIMIT 1;";
                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        return new PendingCaptionItem
                        {
                            Id = reader.GetInt32(0),
                            NodeId = reader.GetInt32(1),
                            TgMessageId = reader.GetInt32(2),
                            NewCaption = reader.GetString(3),
                            ChannelId = !reader.IsDBNull(4) ? Convert.ToInt64(reader[4]) : (long?)null
                        };
                    }
                }
            }
            return null;
        }

        public void RemovePendingCaptionUpdate(int id)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM pending_caption_updates WHERE id = @id;";
                command.Parameters.AddWithValue("@id", id);
                command.ExecuteNonQuery();
            }
        }

        public int GetPendingCaptionCount()
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM pending_caption_updates;";
                var result = command.ExecuteScalar();
                return result != null ? Convert.ToInt32(result) : 0;
            }
        }

        #region Telegram Accounts & Channels Repository

        /// <summary>
        /// Возвращает активный аккаунт Telegram.
        /// </summary>
        public TelegramAccount? GetActiveTelegramAccount()
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT * FROM telegram_accounts WHERE is_active = 1 ORDER BY id ASC LIMIT 1;";
                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        bool tgFolderEnabled = false;
                        string tgFolderTitle = "TGramFS";
                        try
                        {
                            int enOrd = reader.GetOrdinal("tg_folder_enabled");
                            if (enOrd >= 0 && !reader.IsDBNull(enOrd))
                            {
                                tgFolderEnabled = reader.GetInt32(enOrd) == 1;
                            }
                            int titleOrd = reader.GetOrdinal("tg_folder_title");
                            if (titleOrd >= 0 && !reader.IsDBNull(titleOrd))
                            {
                                string rawTitle = reader.GetString(titleOrd);
                                if (!string.IsNullOrWhiteSpace(rawTitle))
                                {
                                    tgFolderTitle = rawTitle.Trim();
                                }
                            }
                        }
                        catch { }

                        return new TelegramAccount
                        {
                            Id = Convert.ToInt32(reader["id"]),
                            ApiId = Convert.ToInt32(reader["api_id"]),
                            ApiHash = Convert.ToString(reader["api_hash"]) ?? string.Empty,
                            PhoneNumber = reader["phone_number"] != DBNull.Value ? Convert.ToString(reader["phone_number"]) : null,
                            SessionPath = Convert.ToString(reader["session_path"]) ?? "user.session",
                            IsActive = Convert.ToInt32(reader["is_active"]) == 1,
                            TgFolderEnabled = tgFolderEnabled,
                            TgFolderTitle = tgFolderTitle,
                            CreatedAt = DateTime.SpecifyKind(Convert.ToDateTime(reader["created_at"]), DateTimeKind.Utc),
                            UpdatedAt = DateTime.SpecifyKind(Convert.ToDateTime(reader["updated_at"]), DateTimeKind.Utc)
                        };
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Создает или обновляет активный аккаунт Telegram.
        /// </summary>
        public TelegramAccount SaveTelegramAccount(int apiId, string apiHash, string? phoneNumber = null, string sessionPath = "user.session")
        {
            var active = GetActiveTelegramAccount();
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                if (active != null)
                {
                    command.CommandText = @"
                        UPDATE telegram_accounts 
                        SET api_id = @apiId, api_hash = @apiHash, phone_number = @phone, session_path = @session, updated_at = CURRENT_TIMESTAMP 
                        WHERE id = @id;";
                    command.Parameters.AddWithValue("@apiId", apiId);
                    command.Parameters.AddWithValue("@apiHash", apiHash);
                    command.Parameters.AddWithValue("@phone", (object?)phoneNumber ?? (object?)active.PhoneNumber ?? DBNull.Value);
                    command.Parameters.AddWithValue("@session", sessionPath);
                    command.Parameters.AddWithValue("@id", active.Id);
                    command.ExecuteNonQuery();
                    return GetActiveTelegramAccount()!;
                }
                else
                {
                    command.CommandText = @"
                        INSERT INTO telegram_accounts (api_id, api_hash, phone_number, session_path, is_active)
                        VALUES (@apiId, @apiHash, @phone, @session, 1);";
                    command.Parameters.AddWithValue("@apiId", apiId);
                    command.Parameters.AddWithValue("@apiHash", apiHash);
                    command.Parameters.AddWithValue("@phone", (object?)phoneNumber ?? DBNull.Value);
                    command.Parameters.AddWithValue("@session", sessionPath);
                    command.ExecuteNonQuery();
                    return GetActiveTelegramAccount()!;
                }
            }
        }

        /// <summary>
        /// Обновляет телефон для аккаунта.
        /// </summary>
        public void UpdateAccountPhone(int accountId, string? phoneNumber)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE telegram_accounts SET phone_number = @phone, updated_at = CURRENT_TIMESTAMP WHERE id = @id;";
                command.Parameters.AddWithValue("@phone", (object?)phoneNumber ?? DBNull.Value);
                command.Parameters.AddWithValue("@id", accountId);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Сбрасывает авторизацию (удаляет телефон) для аккаунта.
        /// </summary>
        public void ClearAccountSession(int accountId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE telegram_accounts SET phone_number = NULL, updated_at = CURRENT_TIMESTAMP WHERE id = @id;";
                command.Parameters.AddWithValue("@id", accountId);
                command.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Обновляет настройки группировки каналов в папку Telegram для аккаунта.
        /// </summary>
        public void UpdateAccountTelegramFolderSettings(int accountId, bool enabled, string title)
        {
            string cleanTitle = string.IsNullOrWhiteSpace(title) ? "TGramFS" : title.Trim();
            if (cleanTitle.Length > 12) cleanTitle = cleanTitle.Substring(0, 12);

            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
                    UPDATE telegram_accounts
                    SET tg_folder_enabled = @enabled,
                        tg_folder_title = @title,
                        updated_at = CURRENT_TIMESTAMP
                    WHERE id = @id;";
                command.Parameters.AddWithValue("@enabled", enabled ? 1 : 0);
                command.Parameters.AddWithValue("@title", cleanTitle);
                command.Parameters.AddWithValue("@id", accountId);
                command.ExecuteNonQuery();
            }
            NotifyNodeChanged();
        }

        /// <summary>
        /// Возвращает основной канал-хранилище (Primary).
        /// </summary>
        public TelegramChannel? GetPrimaryTelegramChannel(int? accountId = null)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                if (accountId.HasValue)
                {
                    command.CommandText = "SELECT * FROM telegram_channels WHERE account_id = @accountId AND is_primary = 1 AND is_active = 1 AND channel_type != 'backup' LIMIT 1;";
                    command.Parameters.AddWithValue("@accountId", accountId.Value);
                }
                else
                {
                    command.CommandText = "SELECT * FROM telegram_channels WHERE is_primary = 1 AND is_active = 1 AND channel_type != 'backup' LIMIT 1;";
                }

                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        return MapReaderToTelegramChannel(reader);
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Возвращает выделенный канал для резервных копий базы данных (channel_type = 'backup').
        /// </summary>
        public TelegramChannel? GetBackupChannel(int? accountId = null)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                if (accountId.HasValue)
                {
                    command.CommandText = "SELECT * FROM telegram_channels WHERE account_id = @accountId AND channel_type = 'backup' AND is_active = 1 LIMIT 1;";
                    command.Parameters.AddWithValue("@accountId", accountId.Value);
                }
                else
                {
                    command.CommandText = "SELECT * FROM telegram_channels WHERE channel_type = 'backup' AND is_active = 1 LIMIT 1;";
                }

                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        return MapReaderToTelegramChannel(reader);
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Сохраняет или обновляет выделенный канал резервных копий базы данных в SQLite.
        /// </summary>
        public void SaveOrUpdateBackupChannel(int accountId, long channelId, long accessHash, string title)
        {
            if (channelId <= 0)
            {
                AppLogger.Warn("NodeRepository", $"Попытка сохранения канала бэкапов с некорректным channelId: {channelId}. Запись отклонена.");
                return;
            }

            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
                    INSERT INTO telegram_channels (account_id, channel_id, access_hash, title, is_primary, is_active, channel_type)
                    VALUES (@accountId, @channelId, @accessHash, @title, 0, 1, 'backup')
                    ON CONFLICT(channel_id) DO UPDATE SET
                        account_id = excluded.account_id,
                        access_hash = excluded.access_hash,
                        title = excluded.title,
                        channel_type = 'backup',
                        is_active = 1,
                        updated_at = CURRENT_TIMESTAMP;
                ";
                command.Parameters.AddWithValue("@accountId", accountId);
                command.Parameters.AddWithValue("@channelId", channelId);
                command.Parameters.AddWithValue("@accessHash", accessHash);
                command.Parameters.AddWithValue("@title", title);
                command.ExecuteNonQuery();
            }
            NotifyNodeChanged();
        }

        /// <summary>
        /// Возвращает канал-хранилище по его Telegram Channel ID.
        /// </summary>
        public TelegramChannel? GetTelegramChannel(long channelId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT * FROM telegram_channels WHERE channel_id = @channelId LIMIT 1;";
                command.Parameters.AddWithValue("@channelId", channelId);
                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        return MapReaderToTelegramChannel(reader);
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Возвращает список всех каналов.
        /// </summary>
        public List<TelegramChannel> GetTelegramChannels(int? accountId = null)
        {
            var list = new List<TelegramChannel>();
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                if (accountId.HasValue)
                {
                    command.CommandText = "SELECT * FROM telegram_channels WHERE account_id = @accountId AND is_active = 1 ORDER BY id ASC;";
                    command.Parameters.AddWithValue("@accountId", accountId.Value);
                }
                else
                {
                    command.CommandText = "SELECT * FROM telegram_channels WHERE is_active = 1 ORDER BY id ASC;";
                }

                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(MapReaderToTelegramChannel(reader));
                    }
                }
            }
            return list;
        }

        /// <summary>
        /// Сохраняет или обновляет канал-хранилище в SQLite.
        /// </summary>
        public void SaveOrUpdateTelegramChannel(int accountId, long channelId, long accessHash, string title, bool isPrimary = true)
        {
            if (channelId <= 0)
            {
                AppLogger.Warn("NodeRepository", $"Попытка сохранения канала с некорректным channelId: {channelId}. Запись отклонена.");
                return;
            }

            using (var connection = _dbManager.GetConnection())
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    if (isPrimary)
                    {
                        using (var resetCmd = connection.CreateCommand())
                        {
                            resetCmd.Transaction = transaction;
                            resetCmd.CommandText = "UPDATE telegram_channels SET is_primary = 0 WHERE account_id = @accountId; DELETE FROM telegram_channels WHERE account_id = @accountId AND channel_id = 0;";
                            resetCmd.Parameters.AddWithValue("@accountId", accountId);
                            resetCmd.ExecuteNonQuery();
                        }
                    }

                    using (var upsertCmd = connection.CreateCommand())
                    {
                        upsertCmd.Transaction = transaction;
                        upsertCmd.CommandText = @"
                            INSERT INTO telegram_channels (account_id, channel_id, access_hash, title, is_primary, is_active, channel_type)
                            VALUES (@accountId, @channelId, @accessHash, @title, @isPrimary, 1, 'storage')
                            ON CONFLICT(channel_id) DO UPDATE SET
                                account_id = excluded.account_id,
                                access_hash = excluded.access_hash,
                                title = excluded.title,
                                is_primary = excluded.is_primary,
                                is_active = 1,
                                updated_at = CURRENT_TIMESTAMP;
                        ";
                        upsertCmd.Parameters.AddWithValue("@accountId", accountId);
                        upsertCmd.Parameters.AddWithValue("@channelId", channelId);
                        upsertCmd.Parameters.AddWithValue("@accessHash", accessHash);
                        upsertCmd.Parameters.AddWithValue("@title", title);
                        upsertCmd.Parameters.AddWithValue("@isPrimary", isPrimary ? 1 : 0);
                        upsertCmd.ExecuteNonQuery();
                    }

                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }

        /// <summary>
        /// Обновляет название канала в базе.
        /// </summary>
        public void UpdateChannelTitle(long channelId, string newTitle)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE telegram_channels SET title = @title, updated_at = CURRENT_TIMESTAMP WHERE channel_id = @channelId;";
                command.Parameters.AddWithValue("@title", newTitle);
                command.Parameters.AddWithValue("@channelId", channelId);
                command.ExecuteNonQuery();
            }
            NotifyNodeChanged();
        }

        private static TelegramChannel MapReaderToTelegramChannel(SqliteDataReader reader)
        {
            string channelType = "storage";
            try
            {
                int colIdx = reader.GetOrdinal("channel_type");
                if (colIdx >= 0 && !reader.IsDBNull(colIdx))
                {
                    channelType = reader.GetString(colIdx);
                }
            }
            catch { }

            return new TelegramChannel
            {
                Id = Convert.ToInt32(reader["id"]),
                AccountId = Convert.ToInt32(reader["account_id"]),
                ChannelId = Convert.ToInt64(reader["channel_id"]),
                AccessHash = Convert.ToInt64(reader["access_hash"]),
                Title = Convert.ToString(reader["title"]) ?? string.Empty,
                IsPrimary = Convert.ToInt32(reader["is_primary"]) == 1,
                IsActive = Convert.ToInt32(reader["is_active"]) == 1,
                ChannelType = channelType,
                CreatedAt = DateTime.SpecifyKind(Convert.ToDateTime(reader["created_at"]), DateTimeKind.Utc),
                UpdatedAt = DateTime.SpecifyKind(Convert.ToDateTime(reader["updated_at"]), DateTimeKind.Utc)
            };
        }

        #endregion

        #region Channel Migration Queue

        /// <summary>
        /// Помещает файлы в персистентную очередь миграции между Telegram-каналами.
        /// </summary>
        public void EnqueueChannelMigrations(IEnumerable<int> nodeIds, long sourceChannelId, long targetChannelId)
        {
            using (var connection = _dbManager.GetConnection())
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    using (var command = connection.CreateCommand())
                    using (var deleteCaptionCmd = connection.CreateCommand())
                    {
                        command.Transaction = transaction;
                        command.CommandText = @"
                            INSERT OR IGNORE INTO pending_channel_migrations (node_id, source_channel_id, target_channel_id, status)
                            VALUES (@nodeId, @sourceChannelId, @targetChannelId, 'pending');
                        ";

                        deleteCaptionCmd.Transaction = transaction;
                        deleteCaptionCmd.CommandText = "DELETE FROM pending_caption_updates WHERE node_id = @nodeId;";

                        var pNodeId = command.Parameters.Add("@nodeId", SqliteType.Integer);
                        command.Parameters.AddWithValue("@sourceChannelId", sourceChannelId);
                        command.Parameters.AddWithValue("@targetChannelId", targetChannelId);
                        var pDelNodeId = deleteCaptionCmd.Parameters.Add("@nodeId", SqliteType.Integer);

                        foreach (int nodeId in nodeIds)
                        {
                            pNodeId.Value = nodeId;
                            command.ExecuteNonQuery();

                            pDelNodeId.Value = nodeId;
                            deleteCaptionCmd.ExecuteNonQuery();
                        }
                    }

                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }

        /// <summary>
        /// Извлекает пачку файлов из очереди миграции каналов для обработки воркером.
        /// </summary>
        public List<ChannelMigrationItem> GetPendingChannelMigrations(int limit = 20)
        {
            var list = new List<ChannelMigrationItem>();
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
                    SELECT id, node_id, source_channel_id, target_channel_id, status
                    FROM pending_channel_migrations
                    WHERE status = 'pending'
                    ORDER BY id ASC
                    LIMIT @limit;
                ";
                command.Parameters.AddWithValue("@limit", limit);

                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(new ChannelMigrationItem
                        {
                            Id = Convert.ToInt32(reader["id"]),
                            NodeId = Convert.ToInt32(reader["node_id"]),
                            SourceChannelId = Convert.ToInt64(reader["source_channel_id"]),
                            TargetChannelId = Convert.ToInt64(reader["target_channel_id"]),
                            Status = Convert.ToString(reader["status"]) ?? "pending"
                        });
                    }
                }
            }
            return list;
        }

        /// <summary>
        /// Удаляет успешно перенесенную запись из очереди миграции каналов.
        /// </summary>
        public void DeleteChannelMigration(int id)
        {
            using (var connection = _dbManager.GetConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM pending_channel_migrations WHERE id = @id;";
                command.Parameters.AddWithValue("@id", id);
                command.ExecuteNonQuery();
            }
        }

        public void ResetStuckChannelMigrationsToPending()
        {
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE pending_channel_migrations SET status = 'pending', updated_at = CURRENT_TIMESTAMP WHERE status != 'pending';";
            command.ExecuteNonQuery();
        }

        public int GetPendingChannelMigrationsCount()
        {
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pending_channel_migrations WHERE status = 'pending';";
            object? res = command.ExecuteScalar();
            return res != null && res != DBNull.Value ? Convert.ToInt32(res) : 0;
        }

        public (int Count, string? FirstFolderName) GetPendingChannelMigrationsSummary()
        {
            using var connection = _dbManager.GetConnection();
            int count = 0;
            using (var countCmd = connection.CreateCommand())
            {
                countCmd.CommandText = "SELECT COUNT(*) FROM pending_channel_migrations WHERE status = 'pending';";
                object? res = countCmd.ExecuteScalar();
                count = res != null && res != DBNull.Value ? Convert.ToInt32(res) : 0;
            }
            if (count <= 0) return (0, null);

            string? folderName = null;
            using (var nameCmd = connection.CreateCommand())
            {
                nameCmd.CommandText = @"
                    SELECT p.id, p.parent_id, p.name
                    FROM pending_channel_migrations m
                    JOIN nodes f ON m.node_id = f.id
                    LEFT JOIN nodes p ON f.parent_id = p.id
                    WHERE m.status = 'pending' AND f.in_trash = 0
                    ORDER BY m.id ASC
                    LIMIT 1;
                ";
                using var reader = nameCmd.ExecuteReader();
                if (reader.Read())
                {
                    int? pId = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                    int? pParentId = reader.IsDBNull(1) ? null : reader.GetInt32(1);
                    string pName = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                    folderName = (!pId.HasValue || pId.Value <= 1 || !pParentId.HasValue || pName == "/")
                        ? "Корень диска"
                        : pName;
                }
            }

            return (count, folderName);
        }

        #endregion

        #region Background Virtual Forward Queue

        /// <summary>
        /// Ставит виртуальную копию в персистентную очередь отложенной пакетной пересылки в Telegram.
        /// Проводник Windows завершает операцию сразу, а воркер пересылает сообщения пачками до 100 ID.
        /// </summary>
        public void EnqueueVirtualForward(
            int targetNodeId,
            int? sourceNodeId,
            int sourceMessageId,
            int? sourcePreviewMessageId,
            long sourceChannelId,
            long targetChannelId,
            List<NodePart>? sourceParts,
            bool includePreview,
            bool enableCaptions,
            string targetFolderName)
        {
            if (targetNodeId <= 0 || sourceMessageId <= 0) return;

            string? partsJson = null;
            if (sourceParts != null && sourceParts.Count > 1)
            {
                var snapshots = sourceParts
                    .OrderBy(p => p.PartIndex)
                    .Select(p => new VirtualForwardPartSnapshot
                    {
                        PartIndex = p.PartIndex,
                        PartSize = p.PartSize,
                        TgMessageId = p.TgMessageId,
                        TgChannelId = p.TgChannelId
                    })
                    .ToList();
                partsJson = JsonSerializer.Serialize(snapshots);
            }

            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO pending_virtual_forwards (
                    target_node_id, source_node_id, source_message_id, source_preview_message_id,
                    source_channel_id, target_channel_id, source_parts_json,
                    include_preview, enable_captions, target_folder_name, status, updated_at
                ) VALUES (
                    @targetNodeId, @sourceNodeId, @sourceMessageId, @sourcePreviewMessageId,
                    @sourceChannelId, @targetChannelId, @sourcePartsJson,
                    @includePreview, @enableCaptions, @targetFolderName, 'pending', CURRENT_TIMESTAMP
                )
                ON CONFLICT(target_node_id) DO UPDATE SET
                    source_node_id = excluded.source_node_id,
                    source_message_id = excluded.source_message_id,
                    source_preview_message_id = excluded.source_preview_message_id,
                    source_channel_id = excluded.source_channel_id,
                    target_channel_id = excluded.target_channel_id,
                    source_parts_json = excluded.source_parts_json,
                    include_preview = excluded.include_preview,
                    enable_captions = excluded.enable_captions,
                    target_folder_name = excluded.target_folder_name,
                    status = 'pending',
                    updated_at = CURRENT_TIMESTAMP;
            ";
            command.Parameters.AddWithValue("@targetNodeId", targetNodeId);
            command.Parameters.AddWithValue("@sourceNodeId", (object?)sourceNodeId ?? DBNull.Value);
            command.Parameters.AddWithValue("@sourceMessageId", sourceMessageId);
            command.Parameters.AddWithValue("@sourcePreviewMessageId", (object?)sourcePreviewMessageId ?? DBNull.Value);
            command.Parameters.AddWithValue("@sourceChannelId", sourceChannelId);
            command.Parameters.AddWithValue("@targetChannelId", targetChannelId);
            command.Parameters.AddWithValue("@sourcePartsJson", (object?)partsJson ?? DBNull.Value);
            command.Parameters.AddWithValue("@includePreview", includePreview ? 1 : 0);
            command.Parameters.AddWithValue("@enableCaptions", enableCaptions ? 1 : 0);
            command.Parameters.AddWithValue("@targetFolderName", targetFolderName ?? string.Empty);
            command.ExecuteNonQuery();
        }

        public void ResetStuckVirtualForwardsToPending()
        {
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE pending_virtual_forwards SET status = 'pending', updated_at = CURRENT_TIMESTAMP WHERE status != 'pending';";
            command.ExecuteNonQuery();
        }

        public int GetPendingVirtualForwardsCount()
        {
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM pending_virtual_forwards WHERE status = 'pending';";
            object? res = command.ExecuteScalar();
            return res != null && res != DBNull.Value ? Convert.ToInt32(res) : 0;
        }

        public (int Count, string? FirstFolderName) GetPendingVirtualForwardsSummary()
        {
            using var connection = _dbManager.GetConnection();
            int count = 0;
            using (var countCmd = connection.CreateCommand())
            {
                countCmd.CommandText = "SELECT COUNT(*) FROM pending_virtual_forwards WHERE status = 'pending';";
                object? res = countCmd.ExecuteScalar();
                count = res != null && res != DBNull.Value ? Convert.ToInt32(res) : 0;
            }
            if (count <= 0) return (0, null);

            string? folderName = null;
            using (var nameCmd = connection.CreateCommand())
            {
                nameCmd.CommandText = "SELECT target_folder_name FROM pending_virtual_forwards WHERE status = 'pending' AND target_folder_name != '' ORDER BY id ASC LIMIT 1;";
                folderName = nameCmd.ExecuteScalar()?.ToString();
            }
            return (count, folderName);
        }

        public List<PendingVirtualForwardItem> GetPendingVirtualForwards(int limit = 200)
        {
            var list = new List<PendingVirtualForwardItem>();
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT id, target_node_id, source_node_id, source_message_id, source_preview_message_id,
                       source_channel_id, target_channel_id, source_parts_json,
                       include_preview, enable_captions, target_folder_name, status
                FROM pending_virtual_forwards
                WHERE status = 'pending'
                ORDER BY id ASC
                LIMIT @limit;
            ";
            command.Parameters.AddWithValue("@limit", limit);

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(MapVirtualForwardReader(reader));
            }
            return list;
        }

        public PendingVirtualForwardItem? TryGetPendingVirtualForwardForNode(int targetNodeId)
        {
            if (targetNodeId <= 0) return null;
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT id, target_node_id, source_node_id, source_message_id, source_preview_message_id,
                       source_channel_id, target_channel_id, source_parts_json,
                       include_preview, enable_captions, target_folder_name, status
                FROM pending_virtual_forwards
                WHERE target_node_id = @targetNodeId
                LIMIT 1;
            ";
            command.Parameters.AddWithValue("@targetNodeId", targetNodeId);

            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                return MapVirtualForwardReader(reader);
            }
            return null;
        }

        public bool HasPendingVirtualForwardsForSourceChannel(long channelId)
        {
            if (channelId == 0) return false;
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT source_channel_id, source_parts_json FROM pending_virtual_forwards;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt64(0) == channelId) return true;
                if (!reader.IsDBNull(1))
                {
                    string json = reader.GetString(1);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        try
                        {
                            var parts = JsonSerializer.Deserialize<List<VirtualForwardPartSnapshot>>(json);
                            if (parts != null && parts.Any(p => p.TgChannelId == channelId))
                            {
                                return true;
                            }
                        }
                        catch { }
                    }
                }
            }
            return false;
        }

        public int UpdatePendingVirtualForwardsTargetChannelForSubtree(int rootNodeId, long newTargetChannelId, string? newFolderName = null)
        {
            if (rootNodeId <= 0) return 0;

            using var connection = _dbManager.GetConnection();
            using (var existsCmd = connection.CreateCommand())
            {
                existsCmd.CommandText = "SELECT EXISTS (SELECT 1 FROM pending_virtual_forwards LIMIT 1);";
                if (Convert.ToInt32(existsCmd.ExecuteScalar()) == 0)
                {
                    return 0;
                }
            }

            var rootNode = GetNodeById(rootNodeId);
            if (rootNode == null) return 0;

            var candidateFiles = new List<(int NodeId, int? ParentId)>();
            if (!rootNode.IsDir)
            {
                candidateFiles.Add((rootNode.Id, rootNode.ParentId));
            }
            else
            {
                var visitedDirs = new HashSet<int> { rootNode.Id };
                var currentDirs = new List<int> { rootNode.Id };
                const int bfsChunkSize = 400;

                while (currentDirs.Count > 0)
                {
                    var nextDirs = new List<int>();
                    for (int offset = 0; offset < currentDirs.Count; offset += bfsChunkSize)
                    {
                        int count = Math.Min(bfsChunkSize, currentDirs.Count - offset);
                        using var cmd = connection.CreateCommand();
                        var pNames = new string[count];
                        for (int i = 0; i < count; i++)
                        {
                            pNames[i] = $"@pid{i}";
                            cmd.Parameters.AddWithValue(pNames[i], currentDirs[offset + i]);
                        }

                        cmd.CommandText = $"SELECT id, is_dir, tg_channel_id, parent_id FROM nodes WHERE parent_id IN ({string.Join(",", pNames)});";
                        using var reader = cmd.ExecuteReader();
                        while (reader.Read())
                        {
                            int childId = reader.GetInt32(0);
                            bool isDir = reader.GetInt32(1) == 1;
                            long childChannelId = reader.IsDBNull(2) ? 0L : reader.GetInt64(2);
                            int? childParentId = reader.IsDBNull(3) ? (int?)null : reader.GetInt32(3);

                            if (isDir)
                            {
                                // Не проникаем во вложенные папки со своим привязанным Telegram-каналом
                                if (childChannelId != 0) continue;
                                if (visitedDirs.Add(childId))
                                {
                                    nextDirs.Add(childId);
                                }
                            }
                            else
                            {
                                candidateFiles.Add((childId, childParentId));
                            }
                        }
                    }
                    currentDirs = nextDirs;
                }
            }

            if (candidateFiles.Count == 0) return 0;

            var parentByNodeId = new Dictionary<int, int?>(candidateFiles.Count);
            foreach (var (nid, pid) in candidateFiles)
            {
                parentByNodeId[nid] = pid;
            }

            var matchedNodeIds = new List<int>();
            const int checkChunkSize = 400;
            var allCandidateIds = parentByNodeId.Keys.ToList();
            for (int offset = 0; offset < allCandidateIds.Count; offset += checkChunkSize)
            {
                int count = Math.Min(checkChunkSize, allCandidateIds.Count - offset);
                using var checkCmd = connection.CreateCommand();
                var pNames = new string[count];
                for (int i = 0; i < count; i++)
                {
                    pNames[i] = $"@cid{i}";
                    checkCmd.Parameters.AddWithValue(pNames[i], allCandidateIds[offset + i]);
                }
                checkCmd.CommandText = $"SELECT target_node_id FROM pending_virtual_forwards WHERE target_node_id IN ({string.Join(",", pNames)});";
                using var r = checkCmd.ExecuteReader();
                while (r.Read())
                {
                    matchedNodeIds.Add(r.GetInt32(0));
                }
            }

            if (matchedNodeIds.Count == 0) return 0;

            var rulesCache = new Dictionary<int, (bool Preview, bool Captions)>();
            var groupedUpdates = new Dictionary<(bool Preview, bool Captions), List<int>>();
            foreach (int nid in matchedNodeIds)
            {
                int? pid = parentByNodeId.TryGetValue(nid, out var p) ? p : null;
                int cacheKey = pid ?? -1;
                if (!rulesCache.TryGetValue(cacheKey, out var rules))
                {
                    rules = (GetEffectivePhotoPreviewEnabled(pid), GetEffectiveCaptionsEnabled(pid));
                    rulesCache[cacheKey] = rules;
                }

                if (!groupedUpdates.TryGetValue(rules, out var list))
                {
                    list = new List<int>();
                    groupedUpdates[rules] = list;
                }
                list.Add(nid);
            }

            int updated = 0;
            const int chunkSize = 400;
            using var transaction = connection.BeginTransaction();
            try
            {
                foreach (var kvp in groupedUpdates)
                {
                    bool includePreview = kvp.Key.Preview;
                    bool enableCaptions = kvp.Key.Captions;
                    var ids = kvp.Value;

                    for (int offset = 0; offset < ids.Count; offset += chunkSize)
                    {
                        int count = Math.Min(chunkSize, ids.Count - offset);
                        using var cmd = connection.CreateCommand();
                        cmd.Transaction = transaction;
                        var pNames = new string[count];
                        for (int i = 0; i < count; i++)
                        {
                            pNames[i] = $"@nid{i}";
                            cmd.Parameters.AddWithValue(pNames[i], ids[offset + i]);
                        }
                        cmd.Parameters.AddWithValue("@targetChId", newTargetChannelId);
                        cmd.Parameters.AddWithValue("@includePreview", includePreview ? 1 : 0);
                        cmd.Parameters.AddWithValue("@enableCaptions", enableCaptions ? 1 : 0);

                        if (!string.IsNullOrEmpty(newFolderName))
                        {
                            cmd.CommandText = $"UPDATE pending_virtual_forwards SET target_channel_id = @targetChId, include_preview = @includePreview, enable_captions = @enableCaptions, target_folder_name = @folderName, updated_at = CURRENT_TIMESTAMP WHERE target_node_id IN ({string.Join(",", pNames)});";
                            cmd.Parameters.AddWithValue("@folderName", newFolderName);
                        }
                        else
                        {
                            cmd.CommandText = $"UPDATE pending_virtual_forwards SET target_channel_id = @targetChId, include_preview = @includePreview, enable_captions = @enableCaptions, updated_at = CURRENT_TIMESTAMP WHERE target_node_id IN ({string.Join(",", pNames)});";
                        }
                        updated += cmd.ExecuteNonQuery();
                    }
                }
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
            return updated;
        }

        public bool CompleteVirtualForward(
            int queueId,
            int targetNodeId,
            int newMessageId,
            int? newPreviewMessageId,
            long effectiveTargetChannelId,
            IEnumerable<NodePart>? newParts = null,
            bool enableCaptionsIfConfigured = true)
        {
            if (queueId <= 0 || targetNodeId <= 0 || newMessageId <= 0) return false;

            var partsList = newParts?.ToList();
            bool shouldQueueCaptions = false;
            Node? freshNode = null;

            using (var connection = _dbManager.GetConnection())
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    // 1. Проверяем, что задача и целевой узел по-прежнему существуют
                    using (var qCheck = connection.CreateCommand())
                    {
                        qCheck.Transaction = transaction;
                        qCheck.CommandText = "SELECT enable_captions FROM pending_virtual_forwards WHERE id = @qid AND target_node_id = @nid LIMIT 1;";
                        qCheck.Parameters.AddWithValue("@qid", queueId);
                        qCheck.Parameters.AddWithValue("@nid", targetNodeId);
                        object? capObj = qCheck.ExecuteScalar();
                        if (capObj == null || capObj == DBNull.Value)
                        {
                            transaction.Rollback();
                            return false;
                        }
                        shouldQueueCaptions = enableCaptionsIfConfigured && Convert.ToInt32(capObj) != 0;
                    }

                    int? existingMsgId = null;
                    byte[]? existingInline = null;
                    int? parentId = null;
                    using (var nCheck = connection.CreateCommand())
                    {
                        nCheck.Transaction = transaction;
                        nCheck.CommandText = "SELECT tg_message_id, inline_data, parent_id FROM nodes WHERE id = @nid LIMIT 1;";
                        nCheck.Parameters.AddWithValue("@nid", targetNodeId);
                        using var nReader = nCheck.ExecuteReader();
                        if (!nReader.Read())
                        {
                            using (var delOrphanQueue = connection.CreateCommand())
                            {
                                delOrphanQueue.Transaction = transaction;
                                delOrphanQueue.CommandText = "DELETE FROM pending_virtual_forwards WHERE id = @qid;";
                                delOrphanQueue.Parameters.AddWithValue("@qid", queueId);
                                delOrphanQueue.ExecuteNonQuery();
                            }
                            transaction.Commit();
                            return false;
                        }
                        existingMsgId = nReader.IsDBNull(0) ? (int?)null : nReader.GetInt32(0);
                        existingInline = nReader.IsDBNull(1) ? null : (byte[])nReader.GetValue(1);
                        parentId = nReader.IsDBNull(2) ? (int?)null : nReader.GetInt32(2);
                    }

                    if ((existingMsgId.HasValue && existingMsgId.Value > 0) || existingInline != null)
                    {
                        // Узел уже был перезаписан реальным файлом до окончания фоновой пересылки
                        using (var delStaleQueue = connection.CreateCommand())
                        {
                            delStaleQueue.Transaction = transaction;
                            delStaleQueue.CommandText = "DELETE FROM pending_virtual_forwards WHERE id = @qid;";
                            delStaleQueue.Parameters.AddWithValue("@qid", queueId);
                            delStaleQueue.ExecuteNonQuery();
                        }
                        transaction.Commit();
                        return false;
                    }

                    // 2. Обновляем ТОЛЬКО Telegram-идентификаторы, сохраняя оригинальные created_at и updated_at файла
                    using (var updateCmd = connection.CreateCommand())
                    {
                        updateCmd.Transaction = transaction;
                        updateCmd.CommandText = @"
                            UPDATE nodes SET
                                tg_message_id = @tgMessageId,
                                tg_preview_message_id = @tgPreviewMessageId,
                                tg_channel_id = @tgChannelId
                            WHERE id = @nodeId;";
                        updateCmd.Parameters.AddWithValue("@tgMessageId", newMessageId);
                        updateCmd.Parameters.AddWithValue("@tgPreviewMessageId", (object?)newPreviewMessageId ?? DBNull.Value);
                        updateCmd.Parameters.AddWithValue("@tgChannelId", effectiveTargetChannelId > 0 ? (object)effectiveTargetChannelId : DBNull.Value);
                        updateCmd.Parameters.AddWithValue("@nodeId", targetNodeId);
                        updateCmd.ExecuteNonQuery();
                    }

                    if (partsList != null && partsList.Count > 1)
                    {
                        SaveNodePartsInternal(connection, targetNodeId, partsList, transaction);
                    }

                    using (var deleteCmd = connection.CreateCommand())
                    {
                        deleteCmd.Transaction = transaction;
                        deleteCmd.CommandText = "DELETE FROM pending_virtual_forwards WHERE id = @qid;";
                        deleteCmd.Parameters.AddWithValue("@qid", queueId);
                        deleteCmd.ExecuteNonQuery();
                    }

                    transaction.Commit();
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }

            NotifyNodeChanged();

            if (shouldQueueCaptions)
            {
                freshNode = GetNodeById(targetNodeId);
                if (freshNode != null && GetEffectiveCaptionsEnabled(freshNode.ParentId))
                {
                    EnqueueCaptionUpdatesForFiles(new List<Node> { freshNode });
                }
            }

            return true;
        }

        public void DeleteVirtualForward(int queueId)
        {
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM pending_virtual_forwards WHERE id = @id;";
            command.Parameters.AddWithValue("@id", queueId);
            command.ExecuteNonQuery();
        }

        private static PendingVirtualForwardItem MapVirtualForwardReader(SqliteDataReader reader)
        {
            string? partsJson = reader.IsDBNull(7) ? null : reader.GetString(7);
            List<NodePart>? parsedParts = null;
            int targetNodeId = reader.GetInt32(1);

            if (!string.IsNullOrWhiteSpace(partsJson))
            {
                try
                {
                    var snapshots = JsonSerializer.Deserialize<List<VirtualForwardPartSnapshot>>(partsJson);
                    if (snapshots != null && snapshots.Count > 0)
                    {
                        parsedParts = snapshots
                            .OrderBy(p => p.PartIndex)
                            .Select(p => new NodePart(targetNodeId, p.PartIndex, p.PartSize, p.TgMessageId, p.TgChannelId))
                            .ToList();
                    }
                }
                catch { }
            }

            return new PendingVirtualForwardItem
            {
                Id = reader.GetInt32(0),
                TargetNodeId = targetNodeId,
                SourceNodeId = reader.IsDBNull(2) ? (int?)null : reader.GetInt32(2),
                SourceMessageId = reader.GetInt32(3),
                SourcePreviewMessageId = reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4),
                SourceChannelId = reader.GetInt64(5),
                TargetChannelId = reader.GetInt64(6),
                SourceParts = parsedParts,
                IncludePreview = reader.GetInt32(8) != 0,
                EnableCaptions = reader.GetInt32(9) != 0,
                TargetFolderName = reader.IsDBNull(10) ? string.Empty : reader.GetString(10),
                Status = reader.IsDBNull(11) ? "pending" : reader.GetString(11)
            };
        }

        #endregion

        #region Составные части больших файлов (node_parts)

        public void SaveNodeParts(int nodeId, IEnumerable<NodePart> parts)
        {
            if (parts == null) return;
            using var connection = _dbManager.GetConnection();
            SaveNodePartsInternal(connection, nodeId, parts);
        }

        private void SaveNodePartsInternal(SqliteConnection connection, int nodeId, IEnumerable<NodePart> parts, SqliteTransaction? transaction = null)
        {
            if (parts == null) return;
            using (var deleteCmd = connection.CreateCommand())
            {
                if (transaction != null) deleteCmd.Transaction = transaction;
                deleteCmd.CommandText = "DELETE FROM node_parts WHERE node_id = @nodeId;";
                deleteCmd.Parameters.AddWithValue("@nodeId", nodeId);
                deleteCmd.ExecuteNonQuery();
            }

            using (var insertCmd = connection.CreateCommand())
            {
                if (transaction != null) insertCmd.Transaction = transaction;
                insertCmd.CommandText = @"
                    INSERT INTO node_parts (node_id, part_index, part_size, tg_message_id, tg_channel_id)
                    VALUES (@nodeId, @partIndex, @partSize, @tgMessageId, @tgChannelId);";
                var pNodeId = insertCmd.Parameters.Add("@nodeId", SqliteType.Integer);
                var pIndex = insertCmd.Parameters.Add("@partIndex", SqliteType.Integer);
                var pSize = insertCmd.Parameters.Add("@partSize", SqliteType.Integer);
                var pMsgId = insertCmd.Parameters.Add("@tgMessageId", SqliteType.Integer);
                var pChId = insertCmd.Parameters.Add("@tgChannelId", SqliteType.Integer);

                foreach (var part in parts)
                {
                    pNodeId.Value = nodeId;
                    pIndex.Value = part.PartIndex;
                    pSize.Value = part.PartSize;
                    pMsgId.Value = part.TgMessageId;
                    pChId.Value = part.TgChannelId;
                    insertCmd.ExecuteNonQuery();
                }
            }
        }

        public List<NodePart> GetNodeParts(int nodeId)
        {
            var list = new List<NodePart>();
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT id, node_id, part_index, part_size, tg_message_id, tg_channel_id, created_at 
                FROM node_parts 
                WHERE node_id = @nodeId 
                ORDER BY part_index ASC;";
            command.Parameters.AddWithValue("@nodeId", nodeId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new NodePart
                {
                    Id = reader.GetInt32(0),
                    NodeId = reader.GetInt32(1),
                    PartIndex = reader.GetInt32(2),
                    PartSize = reader.GetInt64(3),
                    TgMessageId = reader.GetInt32(4),
                    TgChannelId = reader.GetInt64(5),
                    CreatedAt = DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)
                });
            }
            return list;
        }

        public List<NodePart> GetNodePartsByMessageId(int tgMessageId, long? channelId = null)
        {
            var list = new List<NodePart>();
            if (tgMessageId <= 0) return list;

            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            // Ищем node_id, у которого tgMessageId либо в nodes, либо в node_parts (с учётом channelId при наличии)
            if (channelId.HasValue && channelId.Value > 0)
            {
                command.CommandText = @"
                    SELECT np.id, np.node_id, np.part_index, np.part_size, np.tg_message_id, np.tg_channel_id, np.created_at
                    FROM node_parts np
                    WHERE np.node_id = (
                        SELECT id FROM nodes WHERE tg_message_id = @msgId AND tg_channel_id = @chId LIMIT 1
                    )
                    OR np.node_id = (
                        SELECT node_id FROM node_parts WHERE tg_message_id = @msgId AND tg_channel_id = @chId LIMIT 1
                    )
                    ORDER BY np.part_index ASC;";
                command.Parameters.AddWithValue("@chId", channelId.Value);
            }
            else
            {
                command.CommandText = @"
                    SELECT np.id, np.node_id, np.part_index, np.part_size, np.tg_message_id, np.tg_channel_id, np.created_at
                    FROM node_parts np
                    WHERE np.node_id = (
                        SELECT id FROM nodes WHERE tg_message_id = @msgId LIMIT 1
                    )
                    OR np.node_id = (
                        SELECT node_id FROM node_parts WHERE tg_message_id = @msgId LIMIT 1
                    )
                    ORDER BY np.part_index ASC;";
            }
            command.Parameters.AddWithValue("@msgId", tgMessageId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new NodePart
                {
                    Id = reader.GetInt32(0),
                    NodeId = reader.GetInt32(1),
                    PartIndex = reader.GetInt32(2),
                    PartSize = reader.GetInt64(3),
                    TgMessageId = reader.GetInt32(4),
                    TgChannelId = reader.GetInt64(5),
                    CreatedAt = DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc)
                });
            }
            return list;
        }

        public List<(int MessageId, long ChannelId)> GetPartsForNodes(IEnumerable<int> nodeIds)
        {
            var result = new List<(int MessageId, long ChannelId)>();
            var idList = nodeIds?.Where(id => id > 0).Distinct().ToList();
            if (idList == null || idList.Count == 0) return result;

            const int chunkSize = 500;
            using var connection = _dbManager.GetConnection();
            for (int offset = 0; offset < idList.Count; offset += chunkSize)
            {
                int count = Math.Min(chunkSize, idList.Count - offset);
                using var command = connection.CreateCommand();
                var paramNames = new string[count];
                for (int i = 0; i < count; i++)
                {
                    string pName = $"@id{i}";
                    paramNames[i] = pName;
                    command.Parameters.AddWithValue(pName, idList[offset + i]);
                }
                command.CommandText = $"SELECT tg_message_id, tg_channel_id FROM node_parts WHERE node_id IN ({string.Join(",", paramNames)});";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    result.Add((reader.GetInt32(0), reader.GetInt64(1)));
                }
            }
            return result;
        }

        #endregion

        #region Background Queue Monitoring (Read-Only Aggregations)

        public BackgroundQueueCounts GetBackgroundQueueCounts()
        {
            using var connection = _dbManager.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT
                    (SELECT COUNT(*) FROM pending_caption_updates),
                    (SELECT COUNT(*) FROM pending_virtual_forwards WHERE status = 'pending'),
                    (SELECT COUNT(*) FROM (SELECT DISTINCT tg_message_id, channel_id FROM pending_deletions)),
                    (SELECT COUNT(*) FROM pending_channel_migrations WHERE status = 'pending');
            ";

            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                return new BackgroundQueueCounts
                {
                    CaptionsCount = reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                    VirtualForwardsCount = reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                    DeletionsCount = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                    ChannelMigrationsCount = reader.IsDBNull(3) ? 0 : reader.GetInt32(3)
                };
            }

            return new BackgroundQueueCounts();
        }

        public List<BackgroundFolderSummary> GetPendingCaptionFolderSummaries()
        {
            var result = new List<BackgroundFolderSummary>();
            using var connection = _dbManager.GetConnection();

            var resolver = BuildDirectoryPathResolver(connection);
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT n.parent_id, n.id IS NOT NULL AS has_node, COUNT(*) AS cnt, MIN(p.id) AS first_id
                FROM pending_caption_updates p
                LEFT JOIN nodes n ON p.node_id = n.id
                GROUP BY n.parent_id, (n.id IS NOT NULL)
                ORDER BY first_id ASC;
            ";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                int? parentId = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                bool hasNode = !reader.IsDBNull(1) && reader.GetInt32(1) != 0;
                int count = reader.GetInt32(2);

                string folderLabel = hasNode
                    ? FormatFolderDisplayPath(resolver(parentId))
                    : "(Удалённые или без папки)";

                result.Add(new BackgroundFolderSummary
                {
                    GroupKey = hasNode ? $"dir:{parentId ?? 0}" : "orphan",
                    DisplayName = folderLabel,
                    ItemCount = count
                });
            }

            return MergeFolderSummaries(result);
        }

        public List<BackgroundFolderSummary> GetPendingVirtualForwardFolderSummaries()
        {
            var result = new List<BackgroundFolderSummary>();
            using var connection = _dbManager.GetConnection();

            var resolver = BuildDirectoryPathResolver(connection);
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT n.parent_id, n.id IS NOT NULL AS has_node, COALESCE(v.target_folder_name, '') AS folder_name, COUNT(*) AS cnt, MIN(v.id) AS first_id
                FROM pending_virtual_forwards v
                LEFT JOIN nodes n ON v.target_node_id = n.id
                WHERE v.status = 'pending'
                GROUP BY n.parent_id, (n.id IS NOT NULL), COALESCE(v.target_folder_name, '')
                ORDER BY first_id ASC;
            ";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                int? parentId = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                bool hasNode = !reader.IsDBNull(1) && reader.GetInt32(1) != 0;
                string fallbackFolder = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                int count = reader.GetInt32(3);

                string folderLabel;
                if (hasNode)
                {
                    folderLabel = FormatFolderDisplayPath(resolver(parentId));
                }
                else if (!string.IsNullOrWhiteSpace(fallbackFolder))
                {
                    folderLabel = $"/{fallbackFolder.Trim('/')}";
                }
                else
                {
                    folderLabel = "(Ожидающая папка)";
                }

                result.Add(new BackgroundFolderSummary
                {
                    GroupKey = folderLabel,
                    DisplayName = folderLabel,
                    ItemCount = count
                });
            }

            return MergeFolderSummaries(result);
        }

        public List<BackgroundFolderSummary> GetPendingDeletionChannelSummaries()
        {
            var result = new List<BackgroundFolderSummary>();
            using var connection = _dbManager.GetConnection();

            var channelMap = LoadChannelTitleMap(connection);
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT channel_id, COUNT(DISTINCT tg_message_id) AS cnt, MIN(id) AS first_id
                FROM pending_deletions
                GROUP BY channel_id
                ORDER BY first_id ASC;
            ";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                long channelId = reader.IsDBNull(0) ? 0L : reader.GetInt64(0);
                int count = reader.GetInt32(1);

                string label = channelId == 0
                    ? "Основное хранилище"
                    : (channelMap.TryGetValue(channelId, out var title)
                        ? $"Канал: {title}"
                        : $"Канал ID {channelId}");

                result.Add(new BackgroundFolderSummary
                {
                    GroupKey = $"ch:{channelId}",
                    DisplayName = label,
                    ItemCount = count
                });
            }

            return result;
        }

        public List<BackgroundFolderSummary> GetPendingChannelMigrationFolderSummaries()
        {
            var result = new List<BackgroundFolderSummary>();
            using var connection = _dbManager.GetConnection();

            var resolver = BuildDirectoryPathResolver(connection);
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT n.parent_id, n.id IS NOT NULL AS has_node, COUNT(*) AS cnt, MIN(m.id) AS first_id
                FROM pending_channel_migrations m
                LEFT JOIN nodes n ON m.node_id = n.id
                WHERE m.status = 'pending'
                GROUP BY n.parent_id, (n.id IS NOT NULL)
                ORDER BY first_id ASC;
            ";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                int? parentId = reader.IsDBNull(0) ? null : reader.GetInt32(0);
                bool hasNode = !reader.IsDBNull(1) && reader.GetInt32(1) != 0;
                int count = reader.GetInt32(2);

                string folderLabel = hasNode
                    ? FormatFolderDisplayPath(resolver(parentId))
                    : "(Неизвестная папка)";

                result.Add(new BackgroundFolderSummary
                {
                    GroupKey = folderLabel,
                    DisplayName = folderLabel,
                    ItemCount = count
                });
            }

            return MergeFolderSummaries(result);
        }

        private static Func<int?, string> BuildDirectoryPathResolver(SqliteConnection connection)
        {
            var dirs = new Dictionary<int, (int? ParentId, string Name)>();
            int? rootId = null;

            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT id, parent_id, name FROM nodes WHERE is_dir = 1;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    int id = reader.GetInt32(0);
                    int? parentId = reader.IsDBNull(1) ? null : reader.GetInt32(1);
                    string name = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                    dirs[id] = (parentId, name);
                    if (parentId == null && (name == "/" || name == "root" || rootId == null))
                    {
                        rootId = id;
                    }
                }
            }

            var memo = new Dictionary<int, string>();
            return dirId =>
            {
                if (!dirId.HasValue || dirId.Value <= 0 || (rootId.HasValue && dirId.Value == rootId.Value))
                {
                    return "/";
                }

                if (memo.TryGetValue(dirId.Value, out string? cached))
                {
                    return cached;
                }

                var parts = new List<string>();
                var visited = new HashSet<int>();
                int? current = dirId;

                while (current.HasValue && current.Value > 0 && (!rootId.HasValue || current.Value != rootId.Value))
                {
                    if (!visited.Add(current.Value)) break;
                    if (!dirs.TryGetValue(current.Value, out var entry)) break;
                    if (!string.IsNullOrEmpty(entry.Name) && entry.Name != "/")
                    {
                        parts.Add(entry.Name);
                    }
                    current = entry.ParentId;
                }

                parts.Reverse();
                string resolved = parts.Count == 0 ? "/" : "/" + string.Join("/", parts);
                memo[dirId.Value] = resolved;
                return resolved;
            };
        }

        private static Dictionary<long, string> LoadChannelTitleMap(SqliteConnection connection)
        {
            var map = new Dictionary<long, string>();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT channel_id, title FROM telegram_channels;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long chId = reader.GetInt64(0);
                string title = reader.IsDBNull(1) ? $"ID {chId}" : reader.GetString(1);
                map[chId] = title;
            }
            return map;
        }

        private static string FormatFolderDisplayPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path == "/")
            {
                return "/ (Корень диска)";
            }
            return path;
        }

        private static List<BackgroundFolderSummary> MergeFolderSummaries(List<BackgroundFolderSummary> items)
        {
            if (items.Count <= 1) return items;

            var merged = new List<BackgroundFolderSummary>();
            var byDisplay = new Dictionary<string, BackgroundFolderSummary>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in items)
            {
                if (byDisplay.TryGetValue(item.DisplayName, out var existing))
                {
                    existing.ItemCount += item.ItemCount;
                }
                else
                {
                    var clone = new BackgroundFolderSummary
                    {
                        GroupKey = item.GroupKey,
                        DisplayName = item.DisplayName,
                        ItemCount = item.ItemCount
                    };
                    byDisplay[item.DisplayName] = clone;
                    merged.Add(clone);
                }
            }

            return merged;
        }

        #endregion
    }

    public class BackgroundQueueCounts
    {
        public int CaptionsCount { get; set; }
        public int VirtualForwardsCount { get; set; }
        public int DeletionsCount { get; set; }
        public int ChannelMigrationsCount { get; set; }
    }

    public class BackgroundFolderSummary
    {
        public string GroupKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public int ItemCount { get; set; }
    }

    public class PendingCaptionItem
    {
        public int Id { get; set; }
        public int NodeId { get; set; }
        public int TgMessageId { get; set; }
        public string NewCaption { get; set; } = string.Empty;
        public long? ChannelId { get; set; }
    }

    public class ChannelMigrationItem
    {
        public int Id { get; set; }
        public int NodeId { get; set; }
        public long SourceChannelId { get; set; }
        public long TargetChannelId { get; set; }
        public string Status { get; set; } = "pending";
    }

    public class VirtualForwardPartSnapshot
    {
        public int PartIndex { get; set; }
        public long PartSize { get; set; }
        public int TgMessageId { get; set; }
        public long TgChannelId { get; set; }
    }

    public class PendingVirtualForwardItem
    {
        public int Id { get; set; }
        public int TargetNodeId { get; set; }
        public int? SourceNodeId { get; set; }
        public int SourceMessageId { get; set; }
        public int? SourcePreviewMessageId { get; set; }
        public long SourceChannelId { get; set; }
        public long TargetChannelId { get; set; }
        public List<NodePart>? SourceParts { get; set; }
        public bool IncludePreview { get; set; } = true;
        public bool EnableCaptions { get; set; } = true;
        public string TargetFolderName { get; set; } = string.Empty;
        public string Status { get; set; } = "pending";
    }

    public class BoundFolderInfo
    {
        public int NodeId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string FullPath { get; set; } = "/";
        public long ChannelId { get; set; }
        public string ChannelTitle { get; set; } = string.Empty;
    }

    public class FolderRuleItem
    {
        public int NodeId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string FullPath { get; set; } = "/";
        public int Mode { get; set; }
    }

    public class FolderTreeNodeInfo
    {
        public int Id { get; set; }
        public int? ParentId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string FullPath { get; set; } = "/";
        public long? TgChannelId { get; set; }
        public bool IsCustomBoundChannel { get; set; }
        public string? ChannelTitle { get; set; }
        public int? PhotoPreviewMode { get; set; }
        public int? CaptionMode { get; set; }
        public bool EffectivePhotoPreview { get; set; }
        public bool EffectiveCaption { get; set; }
    }
}
