using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Data.Sqlite;
using TGramFS.Services;

namespace TGramFS.Database
{
    public class DatabaseManager
    {
        private readonly string _dbPath;
        private readonly string _connectionString;
        private long _databaseGeneration = 0;
        private static readonly ConditionalWeakTable<object, object> _configuredHandles = new();
        private static readonly object _configuredSentinel = new();

        public long DatabaseGeneration => Interlocked.Read(ref _databaseGeneration);

        public DatabaseManager(string? dbPath = null)
        {
            string path = string.IsNullOrWhiteSpace(dbPath) ? "base.db" : dbPath;
            _dbPath = Path.IsPathRooted(path) ? path : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            _connectionString = $"Data Source={_dbPath};";
        }

        /// <summary>
        /// Инициализация БД при запуске (разворачивание чистой схемы при отсутствии таблиц и создание системных папок)
        /// </summary>
        public void InitializeDatabase()
        {
            using (var connection = new SqliteConnection(_connectionString))
            {
                connection.Open();

                // Включаем WAL режим для конкурентного доступа
                EnableWalMode(connection);

                // Всегда применяем схему (все команды содержат CREATE TABLE/INDEX IF NOT EXISTS)
                ApplySchema(connection);
                EnsureSchemaColumns(connection);
                SeedSystemFolders(connection);
            }
            Interlocked.Increment(ref _databaseGeneration);
        }

        private void EnsureSchemaColumns(SqliteConnection connection)
        {
            try
            {
                // Проверяем наличие колонки tg_channel_id в nodes
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "PRAGMA table_info(nodes);";
                using var reader = cmd.ExecuteReader();
                bool hasTgChannelId = false;
                bool hasFileAttributes = false;
                while (reader.Read())
                {
                    string colName = reader["name"]?.ToString() ?? "";
                    if (colName.Equals("tg_channel_id", StringComparison.OrdinalIgnoreCase))
                    {
                        hasTgChannelId = true;
                    }
                    else if (colName.Equals("file_attributes", StringComparison.OrdinalIgnoreCase))
                    {
                        hasFileAttributes = true;
                    }
                }
                reader.Close();

                if (!hasTgChannelId)
                {
                    using var alterCmd = connection.CreateCommand();
                    alterCmd.CommandText = "ALTER TABLE nodes ADD COLUMN tg_channel_id INTEGER;";
                    alterCmd.ExecuteNonQuery();
                }

                if (!hasFileAttributes)
                {
                    using var alterAttrCmd = connection.CreateCommand();
                    alterAttrCmd.CommandText = "ALTER TABLE nodes ADD COLUMN file_attributes INTEGER NOT NULL DEFAULT 0;";
                    alterAttrCmd.ExecuteNonQuery();
                }

                // Гарантируем наличие таблицы node_parts и ее индекса, а также составного индекса узлов
                using var nodePartsCmd = connection.CreateCommand();
                nodePartsCmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS node_parts (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        node_id INTEGER NOT NULL,
                        part_index INTEGER NOT NULL,
                        part_size INTEGER NOT NULL,
                        tg_message_id INTEGER NOT NULL,
                        tg_channel_id INTEGER NOT NULL,
                        created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
                        FOREIGN KEY (node_id) REFERENCES nodes(id) ON DELETE CASCADE,
                        UNIQUE(node_id, part_index)
                    );
                    CREATE INDEX IF NOT EXISTS idx_node_parts_node ON node_parts(node_id);
                    CREATE INDEX IF NOT EXISTS idx_nodes_tg_message_id ON nodes(tg_message_id);
                    CREATE INDEX IF NOT EXISTS idx_nodes_parent_trash_name ON nodes(parent_id, in_trash, name COLLATE NOCASE);
                ";
                nodePartsCmd.ExecuteNonQuery();

                // Проверяем наличие колонок группировки каналов в папку Telegram в telegram_accounts
                using var accCmd = connection.CreateCommand();
                accCmd.CommandText = "PRAGMA table_info(telegram_accounts);";
                using var accReader = accCmd.ExecuteReader();
                bool hasTgFolderEnabled = false;
                bool hasTgFolderTitle = false;
                while (accReader.Read())
                {
                    string colName = accReader["name"]?.ToString() ?? "";
                    if (colName.Equals("tg_folder_enabled", StringComparison.OrdinalIgnoreCase))
                    {
                        hasTgFolderEnabled = true;
                    }
                    else if (colName.Equals("tg_folder_title", StringComparison.OrdinalIgnoreCase))
                    {
                        hasTgFolderTitle = true;
                    }
                }
                accReader.Close();

                if (!hasTgFolderEnabled)
                {
                    using var alterAccCmd = connection.CreateCommand();
                    alterAccCmd.CommandText = "ALTER TABLE telegram_accounts ADD COLUMN tg_folder_enabled INTEGER NOT NULL DEFAULT 0;";
                    alterAccCmd.ExecuteNonQuery();
                }

                if (!hasTgFolderTitle)
                {
                    using var alterTitleCmd = connection.CreateCommand();
                    alterTitleCmd.CommandText = "ALTER TABLE telegram_accounts ADD COLUMN tg_folder_title TEXT NOT NULL DEFAULT 'TGramFS';";
                    alterTitleCmd.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("Database", $"Проверка схемы колонок: {ex.Message}");
            }
        }

        private bool HasNodesTable(SqliteConnection connection)
        {
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='nodes';";
                    var result = command.ExecuteScalar();
                    return result != null && Convert.ToInt32(result) > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private void EnableWalMode(SqliteConnection connection)
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode=WAL;";
                command.ExecuteNonQuery();
            }
        }

        private const string EmbeddedFallbackSchema = @"
PRAGMA journal_mode=WAL;

-- Таблица аккаунтов / профилей Telegram
CREATE TABLE IF NOT EXISTS telegram_accounts (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    api_id INTEGER NOT NULL DEFAULT 0,
    api_hash TEXT NOT NULL DEFAULT '',
    phone_number TEXT,
    session_path TEXT NOT NULL DEFAULT 'user.session',
    is_active INTEGER NOT NULL DEFAULT 1,
    tg_folder_enabled INTEGER NOT NULL DEFAULT 0,
    tg_folder_title TEXT NOT NULL DEFAULT 'TGramFS',
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
);

-- Таблица подключенных каналов-хранилищ Telegram
CREATE TABLE IF NOT EXISTS telegram_channels (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    account_id INTEGER NOT NULL,
    channel_id INTEGER NOT NULL UNIQUE,
    access_hash INTEGER NOT NULL,
    title TEXT NOT NULL,
    is_primary INTEGER NOT NULL DEFAULT 1,
    is_active INTEGER NOT NULL DEFAULT 1,
    channel_type TEXT NOT NULL DEFAULT 'storage',
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    FOREIGN KEY (account_id) REFERENCES telegram_accounts(id) ON DELETE CASCADE
);

-- Таблица узлов виртуальной файловой системы (Файлы и Папки)
CREATE TABLE IF NOT EXISTS nodes (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    parent_id INTEGER,
    original_node_id INTEGER,
    name TEXT NOT NULL,
    is_dir INTEGER NOT NULL DEFAULT 0,
    version INTEGER NOT NULL DEFAULT 1,
    in_trash INTEGER NOT NULL DEFAULT 0,
    tg_message_id INTEGER,
    tg_preview_message_id INTEGER,
    tg_channel_id INTEGER,
    size INTEGER NOT NULL DEFAULT 0,
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    inline_data BLOB,
    file_attributes INTEGER NOT NULL DEFAULT 0,
    photo_preview_mode INTEGER,
    caption_mode INTEGER,
    
    FOREIGN KEY (parent_id) REFERENCES nodes(id)
);

CREATE INDEX IF NOT EXISTS idx_nodes_parent_id ON nodes(parent_id);
CREATE INDEX IF NOT EXISTS idx_nodes_name ON nodes(name);
CREATE INDEX IF NOT EXISTS idx_nodes_in_trash ON nodes(in_trash);
CREATE INDEX IF NOT EXISTS idx_nodes_tg_message_id ON nodes(tg_message_id);
CREATE INDEX IF NOT EXISTS idx_nodes_parent_trash_name ON nodes(parent_id, in_trash, name COLLATE NOCASE);

CREATE TABLE IF NOT EXISTS pending_channel_migrations (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    node_id INTEGER NOT NULL,
    source_channel_id INTEGER NOT NULL,
    target_channel_id INTEGER NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    UNIQUE(node_id, target_channel_id)
);
CREATE INDEX IF NOT EXISTS idx_pending_migrations_node ON pending_channel_migrations(node_id);

CREATE TABLE IF NOT EXISTS pending_caption_updates (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    node_id INTEGER NOT NULL,
    tg_message_id INTEGER NOT NULL,
    new_caption TEXT NOT NULL,
    channel_id INTEGER NOT NULL DEFAULT 0,
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    status INTEGER NOT NULL DEFAULT 0,
    UNIQUE(channel_id, tg_message_id)
);

CREATE TABLE IF NOT EXISTS pending_virtual_forwards (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    target_node_id INTEGER NOT NULL UNIQUE,
    source_node_id INTEGER,
    source_message_id INTEGER NOT NULL,
    source_preview_message_id INTEGER,
    source_channel_id INTEGER NOT NULL DEFAULT 0,
    target_channel_id INTEGER NOT NULL DEFAULT 0,
    source_parts_json TEXT,
    include_preview INTEGER NOT NULL DEFAULT 1,
    enable_captions INTEGER NOT NULL DEFAULT 1,
    target_folder_name TEXT NOT NULL DEFAULT '',
    status TEXT NOT NULL DEFAULT 'pending',
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
);
CREATE INDEX IF NOT EXISTS idx_pending_vforwards_source_msg ON pending_virtual_forwards(source_message_id, source_channel_id);
CREATE INDEX IF NOT EXISTS idx_pending_vforwards_status_id ON pending_virtual_forwards(status, id);

CREATE TABLE IF NOT EXISTS pending_deletions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    tg_message_id INTEGER NOT NULL,
    channel_id INTEGER NOT NULL DEFAULT 0,
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP
);
CREATE INDEX IF NOT EXISTS idx_pending_deletions_tg_msg ON pending_deletions(tg_message_id);

CREATE TABLE IF NOT EXISTS node_parts (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    node_id INTEGER NOT NULL,
    part_index INTEGER NOT NULL,
    part_size INTEGER NOT NULL,
    tg_message_id INTEGER NOT NULL,
    tg_channel_id INTEGER NOT NULL,
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    FOREIGN KEY (node_id) REFERENCES nodes(id) ON DELETE CASCADE,
    UNIQUE(node_id, part_index)
);
CREATE INDEX IF NOT EXISTS idx_node_parts_node ON node_parts(node_id);
";

        private void ApplySchema(SqliteConnection connection)
        {
            string schemaSql;
            string schemaPath = GetSchemaFilePath();
            
            if (File.Exists(schemaPath))
            {
                schemaSql = File.ReadAllText(schemaPath);
            }
            else
            {
                schemaSql = EmbeddedFallbackSchema;
            }

            var statements = schemaSql.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var rawStatement in statements)
            {
                string statement = rawStatement.Trim();
                if (string.IsNullOrWhiteSpace(statement)) continue;

                using (var command = connection.CreateCommand())
                {
                    command.CommandText = statement;
                    command.ExecuteNonQuery();
                }
            }

            // Миграция: убедимся, что колонка channel_id существует в таблице pending_deletions
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "ALTER TABLE pending_deletions ADD COLUMN channel_id INTEGER NOT NULL DEFAULT 0;";
                    command.ExecuteNonQuery();
                }
            }
            catch
            {
                // Колонка уже существует, игнорируем ошибку
            }

            // Миграция: убедимся, что колонка channel_type существует в таблице telegram_channels
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "ALTER TABLE telegram_channels ADD COLUMN channel_type TEXT NOT NULL DEFAULT 'storage';";
                    command.ExecuteNonQuery();
                }
            }
            catch
            {
                // Колонка уже существует, игнорируем ошибку
            }

            // Миграция: убедимся, что колонка channel_id существует в таблице pending_caption_updates
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "ALTER TABLE pending_caption_updates ADD COLUMN channel_id INTEGER NOT NULL DEFAULT 0;";
                    command.ExecuteNonQuery();
                }
            }
            catch
            {
                // Колонка уже существует, игнорируем ошибку
            }

            // Миграция: перевод pending_caption_updates с одиночного UNIQUE(tg_message_id) на составной UNIQUE(channel_id, tg_message_id)
            try
            {
                bool needsCaptionTableRebuild = false;
                using (var checkCmd = connection.CreateCommand())
                {
                    checkCmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'pending_caption_updates' LIMIT 1;";
                    string? tableSql = checkCmd.ExecuteScalar()?.ToString();
                    if (!string.IsNullOrEmpty(tableSql) &&
                        !tableSql.Contains("UNIQUE(channel_id, tg_message_id)", StringComparison.OrdinalIgnoreCase))
                    {
                        needsCaptionTableRebuild = true;
                    }
                }

                if (!needsCaptionTableRebuild)
                {
                    using (var idxCheckCmd = connection.CreateCommand())
                    {
                        idxCheckCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = 'idx_pending_caption_tg_msg' LIMIT 1;";
                        if (idxCheckCmd.ExecuteScalar() != null)
                        {
                            needsCaptionTableRebuild = true;
                        }
                    }
                }

                if (needsCaptionTableRebuild)
                {
                    using var tx = connection.BeginTransaction();
                    using (var migCmd = connection.CreateCommand())
                    {
                        migCmd.Transaction = tx;
                        migCmd.CommandText = @"
                            DROP INDEX IF EXISTS idx_pending_caption_tg_msg;
                            CREATE TABLE IF NOT EXISTS pending_caption_updates_new (
                                id INTEGER PRIMARY KEY AUTOINCREMENT,
                                node_id INTEGER NOT NULL,
                                tg_message_id INTEGER NOT NULL,
                                new_caption TEXT NOT NULL,
                                channel_id INTEGER NOT NULL DEFAULT 0,
                                created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
                                status INTEGER NOT NULL DEFAULT 0,
                                UNIQUE(channel_id, tg_message_id)
                            );
                            INSERT OR IGNORE INTO pending_caption_updates_new (id, node_id, tg_message_id, new_caption, channel_id, created_at, status)
                            SELECT p.id, p.node_id, p.tg_message_id, p.new_caption, COALESCE(p.channel_id, n.tg_channel_id, 0), p.created_at, p.status
                            FROM pending_caption_updates p
                            LEFT JOIN nodes n ON p.node_id = n.id;
                            DROP TABLE pending_caption_updates;
                            ALTER TABLE pending_caption_updates_new RENAME TO pending_caption_updates;
                        ";
                        migCmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }

                using (var ensureIdxCmd = connection.CreateCommand())
                {
                    ensureIdxCmd.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS idx_pending_caption_channel_msg ON pending_caption_updates(channel_id, tg_message_id);";
                    ensureIdxCmd.ExecuteNonQuery();
                }
            }
            catch
            {
                // Игнорируем ошибку миграции при штатном запуске
            }

            // Миграция: удаление устаревших фиктивных записей каналов-заглушек с channel_id = 0
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "DELETE FROM telegram_channels WHERE channel_id = 0;";
                    command.ExecuteNonQuery();
                }
            }
            catch
            {
                // Игнорируем ошибку
            }

            // Миграция: колонки по-папочных правил превью фото и подписей в таблице nodes
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "ALTER TABLE nodes ADD COLUMN photo_preview_mode INTEGER;";
                    command.ExecuteNonQuery();
                }
            }
            catch
            {
                // Колонка уже существует, игнорируем ошибку
            }

            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "ALTER TABLE nodes ADD COLUMN caption_mode INTEGER;";
                    command.ExecuteNonQuery();
                }
            }
            catch
            {
                // Колонка уже существует, игнорируем ошибку
            }

            // Миграция: таблица персистентной очереди отложенного фонового форвардинга (пакетное виртуальное копирование)
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"
                        CREATE TABLE IF NOT EXISTS pending_virtual_forwards (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            target_node_id INTEGER NOT NULL UNIQUE,
                            source_node_id INTEGER,
                            source_message_id INTEGER NOT NULL,
                            source_preview_message_id INTEGER,
                            source_channel_id INTEGER NOT NULL DEFAULT 0,
                            target_channel_id INTEGER NOT NULL DEFAULT 0,
                            source_parts_json TEXT,
                            include_preview INTEGER NOT NULL DEFAULT 1,
                            enable_captions INTEGER NOT NULL DEFAULT 1,
                            target_folder_name TEXT NOT NULL DEFAULT '',
                            status TEXT NOT NULL DEFAULT 'pending',
                            created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
                            updated_at DATETIME DEFAULT CURRENT_TIMESTAMP
                        );
                        CREATE INDEX IF NOT EXISTS idx_pending_vforwards_source_msg ON pending_virtual_forwards(source_message_id, source_channel_id);
                        CREATE INDEX IF NOT EXISTS idx_pending_vforwards_status_id ON pending_virtual_forwards(status, id);
                    ";
                    command.ExecuteNonQuery();
                }
            }
            catch
            {
                // Игнорируем ошибку
            }
        }

        private string GetSchemaFilePath()
        {
            string path1 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Database", "Schema.sql");
            if (File.Exists(path1)) return path1;

            string path2 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Schema.sql");
            if (File.Exists(path2)) return path2;

            string path3 = Path.Combine(Directory.GetCurrentDirectory(), "Database", "Schema.sql");
            if (File.Exists(path3)) return path3;

            string path4 = Path.Combine(Directory.GetCurrentDirectory(), "TGramFS", "Database", "Schema.sql");
            if (File.Exists(path4)) return path4;

            return path1;
        }

        private void SeedSystemFolders(SqliteConnection connection)
        {
            // 1. Создаем корневую директорию 'Root' (ID = 1), если её нет
            using (var rootCmd = connection.CreateCommand())
            {
                rootCmd.CommandText = @"
                    INSERT INTO nodes (parent_id, name, is_dir)
                    SELECT NULL, 'Root', 1
                    WHERE NOT EXISTS (SELECT 1 FROM nodes WHERE parent_id IS NULL AND name = 'Root');
                ";
                rootCmd.ExecuteNonQuery();
            }

            // 2. Создаем системную корзину '.Trash' (ID = 2) в корневом каталоге, если её нет
            using (var trashCmd = connection.CreateCommand())
            {
                trashCmd.CommandText = @"
                    INSERT INTO nodes (parent_id, name, is_dir)
                    SELECT (SELECT id FROM nodes WHERE parent_id IS NULL AND name = 'Root' LIMIT 1), '.Trash', 1
                    WHERE NOT EXISTS (
                        SELECT 1 FROM nodes 
                        WHERE parent_id = (SELECT id FROM nodes WHERE parent_id IS NULL AND name = 'Root' LIMIT 1) 
                          AND name = '.Trash'
                    );
                ";
                trashCmd.ExecuteNonQuery();
            }
        }

        public string DatabasePath => _dbPath;

        private static readonly object _vacuumLock = new object();
        private static System.Threading.Timer? _debounceVacuumTimer;

        /// <summary>
        /// Выполняет дефрагментацию и оптимизацию базы данных (VACUUM), освобождая дисковое пространство.
        /// </summary>
        public void VacuumDatabase()
        {
            lock (_vacuumLock)
            {
                try
                {
                    AppLogger.Info("Database", "Запуск оптимизации базы данных SQLite (VACUUM)...");
                    using var connection = GetConnection();
                    using var command = connection.CreateCommand();
                    command.CommandText = "VACUUM;";
                    command.ExecuteNonQuery();
                    AppLogger.Info("Database", "Оптимизация базы данных (VACUUM) успешно завершена.");
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Database", $"Ошибка при выполнении VACUUM: {ex.Message}", ex);
                    throw;
                }
            }
        }

        /// <summary>
        /// Отложенный запуск VACUUM с дебаунсом (сжатие выполняется один раз после завершения пачки удалений).
        /// </summary>
        public void ScheduleVacuum(int delayMs = 3000)
        {
            lock (_vacuumLock)
            {
                _debounceVacuumTimer?.Dispose();
                _debounceVacuumTimer = new System.Threading.Timer(_ =>
                {
                    try
                    {
                        VacuumDatabase();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("Database", $"Фоновый отложенный VACUUM завершился с ошибкой: {ex.Message}");
                    }
                }, null, delayMs, System.Threading.Timeout.Infinite);
            }
        }

        /// <summary>
        /// Создает консистентный монолитный снимок базы данных через принудительный сброс WAL и VACUUM INTO.
        /// </summary>
        public void CreateConsistentSnapshot(string targetPath)
        {
            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(targetPath))
            {
                try { File.Delete(targetPath); } catch { }
            }

            lock (_vacuumLock)
            {
                try
                {
                    AppLogger.Info("Database", $"Создание консистентного снимка базы данных в: {targetPath}...");
                    using var connection = GetConnection();

                    // 1. Принудительный сброс всех страниц WAL обратно в основной файл base.db и усечение WAL
                    using (var checkpointCmd = connection.CreateCommand())
                    {
                        checkpointCmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        checkpointCmd.ExecuteNonQuery();
                    }

                    // 2. Создание изолированного атомарного снимка через VACUUM INTO
                    using (var vacuumIntoCmd = connection.CreateCommand())
                    {
                        string escapedPath = targetPath.Replace("'", "''");
                        vacuumIntoCmd.CommandText = $"VACUUM INTO '{escapedPath}';";
                        vacuumIntoCmd.ExecuteNonQuery();
                    }

                    AppLogger.Info("Database", $"Снимок базы данных успешно создан: {targetPath}");
                }
                catch (Exception ex)
                {
                    if (File.Exists(targetPath))
                    {
                        try { File.Delete(targetPath); } catch { }
                    }
                    AppLogger.Error("Database", $"Ошибка при создании снимка базы данных: {ex.Message}", ex);
                    throw;
                }
            }
        }

        /// <summary>
        /// Получает сводную статистику по узлам базы данных для карточки резервного копирования.
        /// </summary>
        public (int totalNodes, int filesCount, int foldersCount, long totalSizeBytes) GetDatabaseStats()
        {
            try
            {
                using var connection = GetConnection();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = @"
                    SELECT 
                        COUNT(*) as total,
                        SUM(CASE WHEN is_dir = 0 THEN 1 ELSE 0 END) as files,
                        SUM(CASE WHEN is_dir = 1 THEN 1 ELSE 0 END) as folders,
                        SUM(size) as total_size
                    FROM nodes 
                    WHERE in_trash = 0;
                ";
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    int total = reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader[0]);
                    int files = reader.IsDBNull(1) ? 0 : Convert.ToInt32(reader[1]);
                    int folders = reader.IsDBNull(2) ? 0 : Convert.ToInt32(reader[2]);
                    long size = reader.IsDBNull(3) ? 0L : Convert.ToInt64(reader[3]);
                    return (total, files, folders, size);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("Database", $"Ошибка получения статистики базы: {ex.Message}");
            }
            return (0, 0, 0, 0L);
        }

        /// <summary>
        /// Безопасно накатывает файл снимка базы данных на основную базу данных base.db.
        /// Создает защитный локальный снимок перед накатом, сбрасывает пулы соединений SQLite,
        /// заменяет файл, удаляет временные WAL/SHM файлы и проводит валидацию целостности.
        /// </summary>
        public void RestoreFromSnapshot(string snapshotFilePath)
        {
            if (!File.Exists(snapshotFilePath))
            {
                throw new FileNotFoundException($"Файл снимка для восстановления не найден: {snapshotFilePath}");
            }

            lock (_vacuumLock)
            {
                AppLogger.Info("Database", $"Начало процедуры восстановления базы из снимка: {snapshotFilePath}...");

                // 1. Сброс всех пулов соединений SQLite, чтобы освободить дескрипторы файлов
                SqliteConnection.ClearAllPools();

                // 2. Создание защитного снимка текущей базы (Safety Snapshot)
                string backupDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "backups");
                Directory.CreateDirectory(backupDir);
                string safetyBackupPath = Path.Combine(backupDir, $"base_pre_restore_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.db");

                if (File.Exists(_dbPath))
                {
                    try
                    {
                        File.Copy(_dbPath, safetyBackupPath, overwrite: true);
                        AppLogger.Info("Database", $"Создан аварийный снимок перед восстановлением: {safetyBackupPath}");
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("Database", $"Не удалось создать аварийный снимок базы: {ex.Message}");
                    }
                }

                // 3. Замена основного файла base.db
                try
                {
                    File.Copy(snapshotFilePath, _dbPath, overwrite: true);

                    // Удаляем связанные WAL и SHM файлы, чтобы база открылась в чистом виде
                    string walPath = _dbPath + "-wal";
                    string shmPath = _dbPath + "-shm";
                    if (File.Exists(walPath)) { try { File.Delete(walPath); } catch { } }
                    if (File.Exists(shmPath)) { try { File.Delete(shmPath); } catch { } }

                    AppLogger.Info("Database", "Файл base.db успешно заменен снимком из бэкапа.");
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Database", $"Ошибка при замене файла base.db: {ex.Message}", ex);
                    // Попытка отката к аварийному снимку при сбое
                    if (File.Exists(safetyBackupPath))
                    {
                        try { File.Copy(safetyBackupPath, _dbPath, overwrite: true); } catch { }
                    }
                    throw;
                }

                // 4. Инициализация и проверка целостности восстановленной базы
                InitializeDatabase();

                using (var connection = GetConnection())
                {
                    using var checkCmd = connection.CreateCommand();
                    checkCmd.CommandText = "PRAGMA integrity_check;";
                    var result = checkCmd.ExecuteScalar()?.ToString();
                    if (result != "ok")
                    {
                        AppLogger.Warn("Database", $"Предупреждение целостности базы данных: {result}");
                    }
                    else
                    {
                        AppLogger.Info("Database", "Целостность восстановленной базы данных подтверждена: ok");
                    }
                }
            }
        }

        public SqliteConnection GetConnection()
        {
            var connection = new SqliteConnection(_connectionString);
            connection.Open();
            ConfigureConnectionPragmasOnce(connection);
            return connection;
        }

        private static void ConfigureConnectionPragmasOnce(SqliteConnection connection)
        {
            var handle = connection.Handle;
            if (handle == null || _configuredHandles.TryGetValue(handle, out _))
            {
                return;
            }

            try
            {
                using var pragmaCmd = connection.CreateCommand();
                pragmaCmd.CommandText = @"
                    PRAGMA synchronous=NORMAL;
                    PRAGMA temp_store=MEMORY;
                    PRAGMA cache_size=-16384;
                    PRAGMA mmap_size=134217728;
                    PRAGMA busy_timeout=5000;
                ";
                pragmaCmd.ExecuteNonQuery();
                _configuredHandles.AddOrUpdate(handle, _configuredSentinel);
            }
            catch
            {
                // Не блокируем открытие соединения при ошибке PRAGMA
            }
        }
    }
}
