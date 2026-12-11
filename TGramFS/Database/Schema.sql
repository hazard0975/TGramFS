-- Включение режима WAL для безопасного конкурентного доступа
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
    channel_id INTEGER NOT NULL UNIQUE,          -- Telegram Channel ID (например 4323453199)
    access_hash INTEGER NOT NULL,                 -- Telegram Channel Access Hash
    title TEXT NOT NULL,                          -- Название канала ("TGramFS Storage")
    is_primary INTEGER NOT NULL DEFAULT 1,        -- 1 = основной канал для новых загрузок
    is_active INTEGER NOT NULL DEFAULT 1,         -- 1 = активен для чтения/записи
    channel_type TEXT NOT NULL DEFAULT 'storage', -- 'storage' для хранения файлов диска, 'backup' для бэкапов базы
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    updated_at DATETIME DEFAULT CURRENT_TIMESTAMP,
    FOREIGN KEY (account_id) REFERENCES telegram_accounts(id) ON DELETE CASCADE
);

-- Таблица узлов виртуальной файловой системы (Файлы и Папки)
CREATE TABLE IF NOT EXISTS nodes (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    parent_id INTEGER,
    original_node_id INTEGER, -- Ссылка на актуальный файл, если это старая версия в корзине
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

-- Индексы для оптимизации поиска
CREATE INDEX IF NOT EXISTS idx_nodes_parent_id ON nodes(parent_id);
CREATE INDEX IF NOT EXISTS idx_nodes_name ON nodes(name);
CREATE INDEX IF NOT EXISTS idx_nodes_in_trash ON nodes(in_trash);
CREATE INDEX IF NOT EXISTS idx_nodes_tg_message_id ON nodes(tg_message_id);
CREATE INDEX IF NOT EXISTS idx_nodes_parent_trash_name ON nodes(parent_id, in_trash, name COLLATE NOCASE);

-- Таблица персистентной очереди гарантированного удаления файлов из Telegram
CREATE TABLE IF NOT EXISTS pending_deletions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    tg_message_id INTEGER NOT NULL,
    channel_id INTEGER NOT NULL DEFAULT 0,
    created_at DATETIME DEFAULT CURRENT_TIMESTAMP
);
CREATE INDEX IF NOT EXISTS idx_pending_deletions_tg_msg ON pending_deletions(tg_message_id);

-- Таблица персистентной очереди миграции файлов между Telegram-каналами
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

-- Таблица персистентной очереди отложенного фонового форвардинга (пакетное виртуальное копирование до 100 ID)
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

-- Таблица составных частей крупногабаритных файлов (> 2 ГБ / 4 ГБ)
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

