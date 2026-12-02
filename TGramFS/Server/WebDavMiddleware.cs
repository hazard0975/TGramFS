using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using TGramFS.Database;
using TGramFS.Models;
using TGramFS.Services;

namespace TGramFS.Server
{
    public static class WebDavMiddleware
    {
        public static Task HandleOptionsAsync(HttpListenerContext context)
        {
            // OPTIONS сообщает клиентам (в т.ч. Проводнику Windows), какие методы поддерживаются
            context.Response.StatusCode = (int)HttpStatusCode.OK;
            // Allow заголовки уже добавлены в основном пайплайне
            return Task.CompletedTask;
        }

        public static async Task HandlePropfindAsync(HttpListenerContext context, NodeRepository repository, bool hideTrashFromRoot = true)
        {
            // Извлекаем путь (убирая параметры запроса)
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);

            // WebDAV обычно запрашивает Depth=1 (папка + прямые дети) или Depth=0 (только сам элемент)
            int depth = 1; 
            string? depthHeader = context.Request.Headers["Depth"];
            if (depthHeader == "0") depth = 0;
            else if (depthHeader == "1") depth = 1;

            // Находим целевой элемент в базе SQLite
            var targetNode = repository.GetNodeByPath(path);
            
            if (targetNode == null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                return;
            }

            // ВАЖНО: Windows WebDAV требует статус 207 Multi-Status
            context.Response.StatusCode = 207;
            context.Response.ContentType = "text/xml; charset=\"utf-8\"";
            
            XNamespace d = "DAV:";
            XNamespace z = "urn:schemas-microsoft-com:";
            var responseElements = new List<XElement>();
            
            // 1. Добавляем сам целевой элемент в XML
            responseElements.Add(CreateResponseElement(d, z, path, targetNode));

            // 2. Если запрошен Depth=1 и это папка, добавляем её внутренности (детей)
            if (depth == 1 && targetNode.IsDir)
            {
                var children = repository.GetChildren(targetNode.Id);
                foreach (var child in children)
                {
                    // Если включено скрытие корзины и мы находимся в корневом каталоге диска, пропускаем .Trash
                    if (hideTrashFromRoot && targetNode.ParentId == null && (child.Name.Equals(".Trash", StringComparison.OrdinalIgnoreCase) || repository.IsTrashFolder(child.Id)))
                    {
                        continue;
                    }

                    // Формируем URL путь для дочернего элемента
                    string childPath = path.TrimEnd('/') + "/" + child.Name;
                    responseElements.Add(CreateResponseElement(d, z, childPath, child));
                }
            }

            // Оборачиваем в корневой тэг <D:multistatus> с поддержкой пространств DAV: и Microsoft Z:
            var multistatus = new XElement(d + "multistatus",
                new XAttribute(XNamespace.Xmlns + "D", d.NamespaceName),
                new XAttribute(XNamespace.Xmlns + "Z", z.NamespaceName),
                responseElements
            );

            // Конвертируем XDocument в байты и отправляем
            var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), multistatus);
            using (var ms = new MemoryStream())
            {
                doc.Save(ms);
                byte[] buffer = ms.ToArray();
                context.Response.ContentLength64 = buffer.Length;
                await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            }
        }

        private static XElement CreateResponseElement(XNamespace d, XNamespace z, string path, Node node)
        {
            // Дата создания (ISO 8601) и дата изменения (RFC 1123) строго в UTC
            var utcCreated = node.CreatedAt.Kind == DateTimeKind.Utc ? node.CreatedAt : DateTime.SpecifyKind(node.CreatedAt, DateTimeKind.Utc);
            var utcUpdated = node.UpdatedAt.Kind == DateTimeKind.Utc ? node.UpdatedAt : DateTime.SpecifyKind(node.UpdatedAt, DateTimeKind.Utc);

            var creationDate = utcCreated.ToString("yyyy-MM-ddTHH:mm:ssZ");
            var lastModified = utcUpdated.ToString("R");
            var creationRfc = utcCreated.ToString("R");

            var prop = new XElement(d + "prop",
                new XElement(d + "creationdate", creationDate),
                new XElement(d + "getlastmodified", lastModified),
                new XElement(z + "Win32CreationTime", creationRfc),
                new XElement(z + "Win32LastModifiedTime", lastModified)
            );

            if (node.IsDir)
            {
                prop.Add(new XElement(d + "resourcetype", new XElement(d + "collection")));
            }
            else
            {
                prop.Add(new XElement(d + "resourcetype"));
                prop.Add(new XElement(d + "getcontentlength", node.Size));
                prop.Add(new XElement(d + "getcontenttype", "application/octet-stream"));
            }

            var propstat = new XElement(d + "propstat",
                prop,
                new XElement(d + "status", "HTTP/1.1 200 OK")
            );

            // Безопасное экранирование сегментов URL
            string escapedHref = string.Join("/", Array.ConvertAll(path.Split('/'), Uri.EscapeDataString));

            return new XElement(d + "response",
                new XElement(d + "href", escapedHref),
                propstat
            );
        }

        private static bool GetParentPathAndName(string fullPath, out string parentPath, out string name)
        {
            parentPath = "/";
            name = "";
            fullPath = fullPath.TrimEnd('/');
            if (string.IsNullOrEmpty(fullPath)) return false; // Корневая папка

            int lastSlash = fullPath.LastIndexOf('/');
            if (lastSlash < 0) return false;

            name = fullPath.Substring(lastSlash + 1);
            parentPath = fullPath.Substring(0, lastSlash);
            if (string.IsNullOrEmpty(parentPath)) parentPath = "/";

            return true;
        }

        public static async Task HandleGetAsync(HttpListenerContext context, NodeRepository repository, TelegramService telegramService)
        {
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);

            var node = repository.GetNodeByPath(path);
            if (node == null || node.IsDir)
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                return;
            }

            long totalSize = node.Size;
            long start = 0;
            long end = totalSize - 1;
            bool isRange = false;

            string? rangeHeader = context.Request.Headers["Range"];
            string userAgent = context.Request.UserAgent ?? "Неизвестный клиент";

            if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes="))
            {
                isRange = true;
                string[] ranges = rangeHeader.Substring(6).Split('-');
                if (ranges.Length >= 1 && long.TryParse(ranges[0], out long parsedStart))
                    start = parsedStart;
                if (ranges.Length >= 2 && long.TryParse(ranges[1], out long parsedEnd))
                    end = parsedEnd;
                else
                    end = totalSize - 1;
            }

            if (start >= totalSize || end >= totalSize || start > end)
            {
                AppLogger.Warn("WebDAV", $"[GET] Недопустимый Range '{rangeHeader}' для '{node.Name}' (размер {totalSize}) | Клиент: {userAgent}");
                context.Response.StatusCode = (int)HttpStatusCode.RequestedRangeNotSatisfiable;
                context.Response.AddHeader("Content-Range", $"bytes */{totalSize}");
                return;
            }

            long length = end - start + 1;

            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength64 = length;
            context.Response.AddHeader("Accept-Ranges", "bytes");

            if (isRange)
            {
                context.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                context.Response.AddHeader("Content-Range", $"bytes {start}-{end}/{totalSize}");
                AppLogger.Info("WebDAV", $"[GET Range] '{node.Name}' | Запрос диапазона: {rangeHeader} (смещение {start}, длина {length} из {totalSize} байт) | Клиент: {userAgent}");
            }
            else
            {
                context.Response.StatusCode = (int)HttpStatusCode.OK;
                AppLogger.Info("WebDAV", $"[GET Full] '{node.Name}' | Запрос ПОЛНОГО файла ({totalSize} байт, Range отсутствует) | Клиент: {userAgent}");
            }

            if (node.TgMessageId.HasValue)
            {
                try
                {
                    await telegramService.DownloadFileAsync(node.TgMessageId.Value, context.Response.OutputStream, start, length, node.Name, totalSize, node.TgChannelId, node.Id, path);
                }
                catch (FileNotFoundException fnfEx)
                {
                    AppLogger.Warn("WebDAV", $"[GET] Файл '{node.Name}' (ID {node.Id}) утрачен в Telegram: {fnfEx.Message}");
                    repository.HandleLostFile(node.Id, node.TgMessageId.Value, fnfEx.Message);
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("WebDAV", $"[GET] Передача '{node.Name}' завершена/прервана: {ex.Message}");
                }
            }
            else if (node.InlineData != null && node.InlineData.Length > 0)
            {
                try
                {
                    int offset = (int)Math.Min(start, (long)node.InlineData.Length);
                    int count = (int)Math.Min(length, (long)(node.InlineData.Length - offset));
                    if (count > 0)
                    {
                        await context.Response.OutputStream.WriteAsync(node.InlineData, offset, count);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Debug("WebDAV", $"[GET Inline] Ошибка передачи inline данных '{node.Name}': {ex.Message}");
                }
            }
            
            try { context.Response.OutputStream.Close(); } catch { }
        }
        
        public static Task HandleHeadAsync(HttpListenerContext context, NodeRepository repository)
        {
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);

            var node = repository.GetNodeByPath(path);
            if (node == null || node.IsDir)
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                try { context.Response.Close(); } catch { }
                return Task.CompletedTask;
            }

            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength64 = node.Size;
            context.Response.AddHeader("Accept-Ranges", "bytes");
            context.Response.AddHeader("Last-Modified", node.UpdatedAt.ToString("R"));
            context.Response.StatusCode = (int)HttpStatusCode.OK;
            try { context.Response.Close(); } catch { }
            return Task.CompletedTask;
        }

        public static async Task HandlePutAsync(HttpListenerContext context, NodeRepository repository, TelegramService telegramService)
        {
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);

            // Прямая запись/загрузка файлов в корзину запрещена
            if (path.Equals("/.Trash", StringComparison.OrdinalIgnoreCase) || 
                path.StartsWith("/.Trash/", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Warn("WebDAV", $"Попытка прямой записи в корзину отклонена: {path}");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                context.Response.OutputStream.Close();
                return;
            }

            if (!GetParentPathAndName(path, out string parentPath, out string name))
            {
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                return;
            }

            var parentNode = repository.GetNodeByPath(parentPath);
            if (parentNode == null)
            {
                // Если клиент (например, Total Commander при синхронизации каталогов, rclone, скрипты бэкапа)
                // выполняет прямую запись в подкаталог без предварительного MKCOL,
                // автоматически создаем недостающую цепочку родительских каталогов
                parentNode = repository.EnsureDirectoryPathExists(parentPath);
                if (parentNode == null)
                {
                    context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                    return;
                }
                AppLogger.Info("WebDAV", $"[PUT] Автоматически создана структура родительских каталогов для '{parentPath}'");
            }

            if (repository.IsNodeInTrash(parentNode.Id))
            {
                AppLogger.Warn("WebDAV", $"Попытка записи файла в подкаталог корзины отклонена: {path}");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                context.Response.OutputStream.Close();
                return;
            }

            long contentLength = context.Request.ContentLength64;
            long totalSize = contentLength;

            try 
            {
                // Проверяем, является ли загружаемый файл аудио или видео (включая временные файлы .tmp софта бэкапа)
                    AudioMetadataResult? audioMeta = null;
                    VideoMetadataResult? videoMeta = null;
                    Stream uploadStream = context.Request.InputStream;
                    long uploadLength = contentLength;
                    byte[]? audioHeaderBuffer = null;

                    if (AudioMetadataExtractor.IsPotentialAudio(name) && uploadLength > 0)
                    {
                        // Извлекаем теги ID3/FLAC только из первых 128 КБ заголовка без полной буферизации файла на диск
                        int headerSizeToRead = (int)Math.Min(AudioMetadataExtractor.HeaderCacheSize, uploadLength);
                        audioHeaderBuffer = new byte[headerSizeToRead];
                        int totalHeaderRead = 0;
                        while (totalHeaderRead < headerSizeToRead)
                        {
                            int r = await context.Request.InputStream.ReadAsync(audioHeaderBuffer, totalHeaderRead, headerSizeToRead - totalHeaderRead);
                            if (r == 0) break;
                            totalHeaderRead += r;
                        }

                        if (totalHeaderRead < headerSizeToRead)
                        {
                            Array.Resize(ref audioHeaderBuffer, totalHeaderRead);
                        }

                        using (var ms = new MemoryStream(audioHeaderBuffer, false))
                        {
                            audioMeta = AudioMetadataExtractor.ExtractFromStream(ms, name);
                        }

                        // Оборачиваем считанный префикс и входящий сетевой сокет в StreamingUploadStream с уведомлением о прогрессе
                        uploadStream = new StreamingUploadStream(
                            context.Request.InputStream, 
                            uploadLength, 
                            audioHeaderBuffer,
                            onProgress: (pos, total) => telegramService.TriggerUploadProgress(name, pos, total));
                    }

                    try
                    {
                        byte[]? inlineBytes = null;
                        int? tgMessageId = null;
                        int? tgPreviewMessageId = null;
                        FileUploadResult? uploadResult = null;

                        // Если размер файла <= 1 байт (пустой плейсхолдер Проводника или probe Total Commander)
                        if (uploadLength <= 1)
                        {
                            if (uploadLength == 1)
                            {
                                using (var ms = new MemoryStream())
                                {
                                    await uploadStream.CopyToAsync(ms);
                                    inlineBytes = ms.ToArray();
                                }
                            }
                            // Не отправляем в Telegram, оставляем tgMessageId = null
                            AppLogger.Info("WebDAV", $"Запрос PUT для '{name}' размера {uploadLength} байт зарегистрирован локально без загрузки в Telegram.");
                        }
                        else
                        {
                            // Определяем красивое имя для отображения в Telegram (если Allway Sync шлет временный .tmp файл)
                            string? tgDisplayName = null;
                            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || 
                                name.EndsWith(".temp", StringComparison.OrdinalIgnoreCase) ||
                                name.StartsWith("allw", StringComparison.OrdinalIgnoreCase))
                            {
                                if (audioMeta != null && !string.IsNullOrEmpty(audioMeta.AudioFormat))
                                {
                                    string audioExt = audioMeta.AudioFormat;
                                    if (!string.IsNullOrEmpty(audioMeta.Artist) && !string.IsNullOrEmpty(audioMeta.Title))
                                    {
                                        tgDisplayName = $"{audioMeta.Artist} - {audioMeta.Title}{audioExt}";
                                    }
                                    else if (!string.IsNullOrEmpty(audioMeta.Title))
                                    {
                                        tgDisplayName = $"{audioMeta.Title}{audioExt}";
                                    }
                                    else
                                    {
                                        tgDisplayName = $"Audio_{DateTime.UtcNow:yyyyMMdd_HHmmss}{audioExt}";
                                    }
                                }
                            }

                            // Вычисляем полный путь с версией для подписи в Telegram (например, "/Music/Rock/Queen/01. Bohemian Rhapsody_v1.mp3")
                            int nextVersion = repository.GetNextVersionForFile(parentNode.Id, name);
                            string parentFullPath = repository.GetNodeFullPath(parentNode.Id);
                            if (parentFullPath == "/") parentFullPath = "";
                            string fileExt = Path.GetExtension(name);
                            string nameNoExt = Path.GetFileNameWithoutExtension(name);
                            string fullPathWithVersion = $"{parentFullPath}/{nameNoExt}_v{nextVersion}{fileExt}";

                            // Прямая потоковая загрузка в Telegram с сохранением TCP Flow Control для Проводника
                            long? targetChannelId = repository.GetEffectiveChannelId(parentNode.Id);
                            bool createGalleryPreview = repository.GetEffectivePhotoPreviewEnabled(parentNode.Id);
                            bool enableCaptions = repository.GetEffectiveCaptionsEnabled(parentNode.Id);
                            string? webDavAudioTagsSummary = AudioMetadataExtractor.FormatTagsSummary(audioMeta);
                            if (audioMeta != null)
                            {
                                AppLogger.Info("WebDAV", $"Отправка аудио '{name}' ({AppLogger.FormatSizeDetailed(uploadLength)}) в Telegram" +
                                    (targetChannelId != null ? $", канал: {targetChannelId}" : "") +
                                    (!string.IsNullOrEmpty(webDavAudioTagsSummary) ? $", теги: '{webDavAudioTagsSummary}'" : "") + "...");
                            }
                            uploadResult = await telegramService.UploadFileAsync(uploadStream, name, uploadLength, displayFileName: tgDisplayName, caption: fullPathWithVersion, audioMeta: audioMeta, videoMeta: videoMeta, targetChannelId: targetChannelId, createGalleryPreview: createGalleryPreview, enableCaptions: enableCaptions);
                            tgMessageId = uploadResult?.MessageId;
                            tgPreviewMessageId = uploadResult?.PreviewMessageId;

                            if (tgMessageId != null && audioMeta?.HasBadTags == true)
                            {
                                AppLogger.LogBadAudioTag(path, null, uploadLength, tgMessageId, webDavAudioTagsSummary);
                            }
                        }
                        
                        DateTime? headerLastModified = null;
                        string? mtimeHeader = context.Request.Headers["X-OC-MTime"];
                        if (!string.IsNullOrEmpty(mtimeHeader) && TryParseWebDavDate(mtimeHeader, out var parsedMTime))
                        {
                            headerLastModified = parsedMTime;
                        }
                        else
                        {
                            string? lastModHeader = context.Request.Headers["Last-Modified"];
                            if (!string.IsNullOrEmpty(lastModHeader) && TryParseWebDavDate(lastModHeader, out var parsedLastMod))
                            {
                                headerLastModified = parsedLastMod;
                            }
                        }

                        // Записываем инфу в базу с встроенными байтами при необходимости (без аудио-тегов в БД)
                        int newNodeId = repository.CreateOrUpdateFile(parentNode.Id, name, totalSize, tgMessageId, tgPreviewMessageId, inlineBytes, headerLastModified, parts: uploadResult?.Parts);
                        if (newNodeId > 0 && uploadResult != null)
                        {
                            telegramService.EnqueuePendingCaptions(newNodeId, uploadResult);
                        }

                        context.Response.StatusCode = (int)HttpStatusCode.Created;
                    }
                    finally
                    {
                        if (uploadStream != context.Request.InputStream)
                        {
                            try { uploadStream.Dispose(); } catch { }
                        }
                    }
            }
            catch (Exception ex)
            {
                AppLogger.Error("WebDAV", $"Ошибка загрузки файла {name}: {ex.Message}", ex);
                // В случае ошибки возвращаем 500. Проводник или софт бэкапа перехватят и повторят
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
            }
            finally
            {
                context.Response.OutputStream.Close();
            }
        }

        public static Task HandleMkColAsync(HttpListenerContext context, NodeRepository repository)
        {
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);

            // Создание папок напрямую в корзине запрещено
            if (path.Equals("/.Trash", StringComparison.OrdinalIgnoreCase) || 
                path.StartsWith("/.Trash/", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Warn("WebDAV", $"Попытка создания папки в корзине отклонена: {path}");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return Task.CompletedTask;
            }

            if (!GetParentPathAndName(path, out string parentPath, out string name))
            {
                context.Response.StatusCode = (int)HttpStatusCode.Conflict; // Нельзя создать корень
                return Task.CompletedTask;
            }

            var parentNode = repository.GetNodeByPath(parentPath);
            if (parentNode == null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.Conflict; // Нет родительской папки
                return Task.CompletedTask;
            }

            if (repository.IsNodeInTrash(parentNode.Id))
            {
                AppLogger.Warn("WebDAV", $"Попытка создания папки внутри подкаталога корзины отклонена: {path}");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return Task.CompletedTask;
            }

            bool created = repository.CreateFolder(parentNode.Id, name);
            context.Response.StatusCode = created ? (int)HttpStatusCode.Created : (int)HttpStatusCode.MethodNotAllowed;
            return Task.CompletedTask;
        }

        public static Task HandleDeleteAsync(HttpListenerContext context, NodeRepository repository, Services.TelegramService telegramService, bool autoVacuum = true)
        {
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);
            var node = repository.GetNodeByPath(path);

            if (node == null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                return Task.CompletedTask;
            }

            // Защита системной папки .Trash от удаления снаружи (например, при Ctrl+A в корне):
            // Папка корзины защищена от удаления; возвращаем 204 No Content, чтобы клиент продолжил без ошибок
            if (repository.IsTrashFolder(node.Id) || path.TrimEnd('/').Equals("/.Trash", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Warn("WebDAV", "Запрос на удаление папки '.Trash' отклонен: системная корзина защищена от удаления.");
                context.Response.StatusCode = (int)HttpStatusCode.NoContent;
                return Task.CompletedTask;
            }

            // Проверяем, находится ли файл уже в корзине или помечен ли он как удаленный.
            // Но также, если путь начинается с "/.Trash/", то это перманентное удаление содержимого корзины!
            bool isPermanent = node.InTrash || path.StartsWith("/.Trash/", StringComparison.OrdinalIgnoreCase);

            if (isPermanent)
            {
                // Получаем все физические узлы поддерева снизу вверх: сначала файлы, затем папки от самых глубоких к корню
                var nodesToDelete = repository.GetPhysicalSubtreeNodesBottomUp(node.Id);

                // 1. Вычисляем кастомные каналы, которые будут полностью уничтожены в Telegram вместе с удаляемой папкой
                long primaryChannelId = repository.GetPrimaryTelegramChannel()?.ChannelId ?? 0;
                var channelsToDestroy = new HashSet<long>();

                var candidateChannelsToDestroy = nodesToDelete
                    .Where(n => n.TgChannelId.HasValue && n.TgChannelId.Value != 0 && n.TgChannelId.Value != primaryChannelId)
                    .Select(n => n.TgChannelId!.Value)
                    .Distinct()
                    .ToList();

                foreach (var chId in candidateChannelsToDestroy)
                {
                    int nodesInSubtreeForChannel = nodesToDelete.Count(n => n.TgChannelId == chId);
                    int totalNodesInDbForChannel = repository.GetNodeCountForChannel(chId);
                    if (totalNodesInDbForChannel > 0 && totalNodesInDbForChannel <= nodesInSubtreeForChannel)
                    {
                        channelsToDestroy.Add(chId);
                        telegramService.MarkChannelPendingDeletion(chId);
                    }
                }

                // 2. Собираем сообщения: файлы каналов, уничтожаемых целиком через Channels_DeleteChannel,
                // не спамят очередь поштучного удаления сообщений
                var deletionItems = new List<(int MessageId, long ChannelId)>();
                var dbNodeIds = new List<int>();

                foreach (var n in nodesToDelete)
                {
                    dbNodeIds.Add(n.Id);

                    long fileChannelId = n.TgChannelId ?? repository.GetEffectiveChannelId(n.ParentId) ?? primaryChannelId;
                    if (channelsToDestroy.Contains(fileChannelId))
                    {
                        // Сообщения этого канала мгновенно уничтожаются на сервере Telegram вместе с самим каналом
                        continue;
                    }

                    if (n.TgMessageId.HasValue && n.TgMessageId.Value > 0)
                    {
                        deletionItems.Add((n.TgMessageId.Value, fileChannelId));
                    }
                    else if (!n.IsDir)
                    {
                        AppLogger.Warn("WebDAV", $"[HandleDeleteAsync Subtree] ВНИМАНИЕ: Файл '{n.Name}' (ID {n.Id}) не имеет TgMessageId в БД (null/0). Сообщение в Telegram не может быть удалено!");
                    }
                    if (n.TgPreviewMessageId.HasValue && n.TgPreviewMessageId.Value > 0)
                    {
                        deletionItems.Add((n.TgPreviewMessageId.Value, fileChannelId));
                    }
                    AppLogger.Debug("WebDAV", $"[HandleDeleteAsync Subtree] Элемент поддерева: ID {n.Id} ('{n.Name}'), IsDir={n.IsDir}, InTrash={n.InTrash}, ParentId={n.ParentId}, TgMessageId={n.TgMessageId?.ToString() ?? "NULL"}, TgPreviewMessageId={n.TgPreviewMessageId?.ToString() ?? "NULL"}");
                }

                // Атомарно помещаем сообщения в гарантированную очередь удаления и удаляем узлы из базы
                repository.EnqueuePermanentDeletion(deletionItems, dbNodeIds);
                AppLogger.Info("WebDAV", $"Перманентное удаление '{node.Name}': удалено {dbNodeIds.Count} узлов из базы, {deletionItems.Count} сообщений отправлено в очередь очистки Telegram.");

                if (deletionItems.Count > 0)
                {
                    telegramService.TriggerDeletionQueueProcessing();
                }

                // 3. Авто-удаление уничтожаемых каналов из Telegram
                foreach (var chId in channelsToDestroy)
                {
                    AppLogger.Info("WebDAV", $"Канал Telegram ID {chId} больше не содержит активных папок на диске. Авто-удаление канала и всех его сообщений из Telegram...");
                    _ = Task.Run(async () =>
                    {
                        await telegramService.DeleteChannelAsync(chId);
                        repository.DeleteTelegramChannel(chId);
                    });
                }

                // Автоматическое фоновое сжатие базы SQLite с дебаунсом (через 3 сек спокойствия)
                if (autoVacuum)
                {
                    repository.ScheduleVacuum(3000);
                }
            }
            else
            {
                // Обычное мягкое удаление в корзину
                repository.SoftDeleteNode(node.Id);
                AppLogger.Info("WebDAV", $"Узел '{node.Name}' перемещен в корзину (.Trash).");
            }

            context.Response.StatusCode = (int)HttpStatusCode.NoContent;
            return Task.CompletedTask;
        }

        public static Task HandleMoveAsync(HttpListenerContext context, NodeRepository repository, Services.TelegramService? telegramService = null)
        {
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);
            var sourceNode = repository.GetNodeByPath(path);

            if (sourceNode == null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                return Task.CompletedTask;
            }

            // Защита системной папки .Trash от перемещения или переименования
            if (repository.IsTrashFolder(sourceNode.Id) || path.TrimEnd('/').Equals("/.Trash", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Warn("WebDAV", "Попытка переименования или перемещения системной папки '.Trash' отклонена.");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return Task.CompletedTask;
            }

            string? destinationHeader = context.Request.Headers["Destination"];
            if (string.IsNullOrEmpty(destinationHeader))
            {
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                return Task.CompletedTask;
            }

            Uri destUri = new Uri(destinationHeader);
            string destPath = Uri.UnescapeDataString(destUri.LocalPath);

            string normalizedDestPath = destPath.TrimEnd('/');
            if (normalizedDestPath.Equals("/.Trash", StringComparison.OrdinalIgnoreCase) ||
                destPath.StartsWith("/.Trash/", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Warn("WebDAV", $"[MOVE] Попытка перемещения или переименования внутри/в корзину отклонена: '{path}' -> '{destPath}'.");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return Task.CompletedTask;
            }

            if (!GetParentPathAndName(destPath, out string destParentPath, out string destName))
            {
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                return Task.CompletedTask;
            }

            var destParentNode = repository.GetNodeByPath(destParentPath);
            if (destParentNode == null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                return Task.CompletedTask;
            }

            if (repository.IsNodeInTrash(destParentNode.Id))
            {
                AppLogger.Warn("WebDAV", $"[MOVE] Попытка перемещения или переименования в подкаталог корзины отклонена: '{path}' -> '{destPath}'.");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return Task.CompletedTask;
            }

            // Проверка заголовка Overwrite (по умолчанию 'T' согласно RFC 4918 Section 9.9)
            string? overwriteHeader = context.Request.Headers["Overwrite"];
            bool overwrite = string.IsNullOrEmpty(overwriteHeader) || string.Equals(overwriteHeader, "T", StringComparison.OrdinalIgnoreCase);

            var existingDestNode = repository.GetChildByName(destParentNode.Id, destName, inTrash: false);
            if (existingDestNode != null && existingDestNode.Id != sourceNode.Id)
            {
                if (!overwrite)
                {
                    AppLogger.Warn("WebDAV", $"[MOVE] Назначение '{destPath}' уже существует, Overwrite={overwriteHeader}. Отклонено 412 Precondition Failed.");
                    context.Response.StatusCode = (int)HttpStatusCode.PreconditionFailed; // 412
                    return Task.CompletedTask;
                }

                AppLogger.Info("WebDAV", $"[MOVE] Замена существующего элемента '{existingDestNode.Name}' (ID {existingDestNode.Id}) при перемещении. Отправка в корзину...");
                repository.SoftDeleteNode(existingDestNode.Id);
            }

            bool wasInTrash = sourceNode.InTrash || repository.IsNodeInTrash(sourceNode.Id);
            bool targetInTrash = destParentNode.InTrash || repository.IsNodeInTrash(destParentNode.Id);
            long? sourceChannelId = repository.GetEffectiveChannelId(sourceNode.ParentId);
            long? targetChannelId = repository.GetEffectiveChannelId(destParentNode.Id);
            bool isBoundDir = sourceNode.IsDir && sourceNode.TgChannelId.HasValue && sourceNode.TgChannelId.Value != 0;

            bool skipCaptionQueueOnMove = false;
            if (!targetInTrash && targetChannelId.HasValue && telegramService != null)
            {
                if (sourceNode.IsDir && !isBoundDir && (wasInTrash || sourceChannelId != targetChannelId))
                {
                    skipCaptionQueueOnMove = true;
                }
                else if (!sourceNode.IsDir)
                {
                    long actualSourceChannelIdPre = (sourceNode.TgChannelId.HasValue && sourceNode.TgChannelId.Value != 0)
                        ? sourceNode.TgChannelId.Value
                        : (sourceChannelId ?? 0);
                    if (actualSourceChannelIdPre != 0 && actualSourceChannelIdPre != targetChannelId.Value && sourceNode.TgMessageId.HasValue && sourceNode.TgMessageId.Value > 0)
                    {
                        skipCaptionQueueOnMove = true;
                    }
                }
            }

            repository.MoveNode(sourceNode.Id, destParentNode.Id, destName, skipCaptionQueue: skipCaptionQueueOnMove);
            AppLogger.Info("WebDAV", $"Узел '{sourceNode.Name}' успешно перемещен/переименован в '{destName}'.");

            if (sourceNode.IsDir)
            {
                if (isBoundDir)
                {
                    if (telegramService != null)
                    {
                        long primaryId = repository.GetPrimaryTelegramChannel()?.ChannelId ?? 0;
                        long? parentEffectiveChannelId = repository.GetEffectiveChannelId(sourceNode.ParentId);
                        if (sourceNode.TgChannelId!.Value != primaryId && sourceNode.TgChannelId.Value != parentEffectiveChannelId)
                        {
                            long channelToEdit = sourceNode.TgChannelId.Value;
                            string titleToEdit = destName;
                            _ = Task.Run(async () =>
                            {
                                await telegramService.EditChannelTitleAsync(channelToEdit, titleToEdit);
                            });
                        }
                    }

                    if (!targetInTrash)
                    {
                        int updatedBoundVForwards = repository.UpdatePendingVirtualForwardsTargetChannelForSubtree(sourceNode.Id, sourceNode.TgChannelId!.Value, destName);
                        if (updatedBoundVForwards > 0)
                        {
                            telegramService?.TriggerVirtualForwardProcessing();
                            AppLogger.Info("WebDAV", $"[MOVE] Для {updatedBoundVForwards} файлов фонового форвардинга внутри привязанной папки '{destName}' обновлены правила/папка назначения.");
                        }
                    }
                }
                else if (!targetInTrash && targetChannelId.HasValue)
                {
                    var migratedNodeIds = new HashSet<int>();
                    if ((wasInTrash || sourceChannelId != targetChannelId) && telegramService != null)
                    {
                        var migrationFiles = repository.GetFilesForChannelMigration(sourceNode.Id)
                            .Where(n => n.TgMessageId.HasValue && n.TgMessageId.Value > 0)
                            .OrderBy(n => n.TgMessageId!.Value)
                            .ToList();

                        var groupsBySource = migrationFiles
                            .Select(n => new
                            {
                                NodeId = n.Id,
                                SourceChannelId = (n.TgChannelId.HasValue && n.TgChannelId.Value != 0)
                                    ? n.TgChannelId.Value
                                    : (sourceChannelId ?? 0)
                            })
                            .Where(x => x.SourceChannelId != 0 && x.SourceChannelId != targetChannelId.Value)
                            .GroupBy(x => x.SourceChannelId)
                            .ToList();

                        int totalQueued = 0;
                        foreach (var group in groupsBySource)
                        {
                            var ids = group.Select(x => x.NodeId).ToList();
                            repository.EnqueueChannelMigrations(ids, group.Key, targetChannelId.Value);
                            foreach (int id in ids) migratedNodeIds.Add(id);
                            totalQueued += ids.Count;
                        }

                        if (totalQueued > 0)
                        {
                            telegramService.TriggerChannelMigrationProcessing();
                            AppLogger.Info("WebDAV", $"[MOVE] Перемещение папки '{destName}': {totalQueued} файлов поставлено в очередь миграции каналов (-> {targetChannelId.Value}).");
                        }
                    }

                    if (skipCaptionQueueOnMove)
                    {
                        repository.EnqueueCaptionUpdatesForSubtreeIfEnabledExcluding(sourceNode.Id, migratedNodeIds);
                    }

                    int updatedPendingVForwards = repository.UpdatePendingVirtualForwardsTargetChannelForSubtree(sourceNode.Id, targetChannelId.Value, destName);
                    if (updatedPendingVForwards > 0)
                    {
                        telegramService?.TriggerVirtualForwardProcessing();
                        AppLogger.Info("WebDAV", $"[MOVE] Для {updatedPendingVForwards} файлов фонового форвардинга внутри '{destName}' обновлён целевой канал/правила -> {targetChannelId.Value}.");
                    }
                }
            }
            else if (!targetInTrash && targetChannelId.HasValue)
            {
                long actualSourceChannelId = (sourceNode.TgChannelId.HasValue && sourceNode.TgChannelId.Value != 0)
                    ? sourceNode.TgChannelId.Value
                    : (sourceChannelId ?? 0);

                if (telegramService != null && actualSourceChannelId != 0 && actualSourceChannelId != targetChannelId.Value && sourceNode.TgMessageId.HasValue && sourceNode.TgMessageId.Value > 0)
                {
                    repository.EnqueueChannelMigrations(new[] { sourceNode.Id }, actualSourceChannelId, targetChannelId.Value);
                    telegramService.TriggerChannelMigrationProcessing();
                    AppLogger.Info("WebDAV", $"[MOVE] Перемещение файла '{sourceNode.Name}': поставлен в очередь миграции каналов ({actualSourceChannelId} -> {targetChannelId.Value}).");
                }
                else if ((sourceNode.TgMessageId ?? 0) <= 0)
                {
                    string folderLabel = destParentNode.Id > 1 ? destParentNode.Name : "Корень диска";
                    int updatedPendingVForward = repository.UpdatePendingVirtualForwardsTargetChannelForSubtree(sourceNode.Id, targetChannelId.Value, folderLabel);
                    if (updatedPendingVForward > 0)
                    {
                        telegramService?.TriggerVirtualForwardProcessing();
                        AppLogger.Info("WebDAV", $"[MOVE] Для файла фонового форвардинга '{sourceNode.Name}' обновлён целевой канал/правила -> {targetChannelId.Value}.");
                    }
                }
            }

            context.Response.StatusCode = (int)HttpStatusCode.Created;
            return Task.CompletedTask;
        }

        public static async Task HandleCopyAsync(HttpListenerContext context, NodeRepository repository, Services.TelegramService telegramService)
        {
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);
            var sourceNode = repository.GetNodeByPath(path);

            if (sourceNode == null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                return;
            }

            // Защита системной папки .Trash от копирования наружу
            if (repository.IsTrashFolder(sourceNode.Id) || path.TrimEnd('/').Equals("/.Trash", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Warn("WebDAV", "Попытка копирования системной папки '.Trash' отклонена.");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return;
            }

            string? destinationHeader = context.Request.Headers["Destination"];
            if (string.IsNullOrEmpty(destinationHeader))
            {
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                return;
            }

            Uri destUri = new Uri(destinationHeader, UriKind.RelativeOrAbsolute);
            string destPath = destUri.IsAbsoluteUri ? Uri.UnescapeDataString(destUri.LocalPath) : Uri.UnescapeDataString(destinationHeader);

            string normalizedCopyDestPath = destPath.TrimEnd('/');
            if (normalizedCopyDestPath.Equals("/.Trash", StringComparison.OrdinalIgnoreCase) ||
                destPath.StartsWith("/.Trash/", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Warn("WebDAV", $"[COPY] Попытка копирования в корзину отклонена: '{path}' -> '{destPath}'.");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return;
            }

            if (!GetParentPathAndName(destPath, out string destParentPath, out string destName))
            {
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                return;
            }

            var destParentNode = repository.GetNodeByPath(destParentPath);
            if (destParentNode == null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                return;
            }

            if (repository.IsNodeInTrash(destParentNode.Id))
            {
                AppLogger.Warn("WebDAV", $"[COPY] Попытка копирования в подкаталог корзины отклонена: '{path}' -> '{destPath}'.");
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return;
            }

            // Проверка заголовка Overwrite (по умолчанию 'T' согласно RFC 4918)
            string overwriteHeader = context.Request.Headers["Overwrite"] ?? "T";
            bool overwrite = !string.Equals(overwriteHeader, "F", StringComparison.OrdinalIgnoreCase);

            var existingDestNode = repository.GetNodeByPath(destPath);
            if (existingDestNode != null)
            {
                if (!overwrite)
                {
                    context.Response.StatusCode = 412; // Precondition Failed
                    return;
                }

                // При перезаписи мягко удаляем старый узел
                repository.SoftDeleteNode(existingDestNode.Id);
            }

            int statusCode = existingDestNode != null ? (int)HttpStatusCode.NoContent : (int)HttpStatusCode.Created;

            if (sourceNode.IsDir)
            {
                // Копирование папки
                bool created = repository.CreateFolder(destParentNode.Id, destName);
                if (!created)
                {
                    context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                    return;
                }

                var newFolderNode = repository.GetNodeByPath(destPath);
                if (newFolderNode != null)
                {
                    string depthHeader = context.Request.Headers["Depth"] ?? "infinity";
                    if (!string.Equals(depthHeader, "0", StringComparison.OrdinalIgnoreCase))
                    {
                        await CopyDirectorySubtreeAsync(sourceNode.Id, newFolderNode.Id, repository, telegramService);
                    }
                }
            }
            else
            {
                // Копирование файла
                bool success = await CopySingleFileAsync(sourceNode, destParentNode.Id, destName, repository, telegramService);
                if (!success)
                {
                    context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                    return;
                }
            }

            AppLogger.Info("WebDAV", $"[COPY] Узел '{sourceNode.Name}' успешно скопирован в '{destPath}'.");
            context.Response.StatusCode = statusCode;
        }

        private static async Task<bool> CopySingleFileAsync(
            Node sourceFile, 
            int destParentId, 
            string destFileName, 
            NodeRepository repository, 
            Services.TelegramService telegramService)
        {
            try
            {
                if (sourceFile.TgMessageId.HasValue && sourceFile.TgMessageId.Value > 0)
                {
                    long? sourceChannelId = repository.GetEffectiveChannelId(sourceFile.ParentId);
                    long? targetChannelId = repository.GetEffectiveChannelId(destParentId);

                    string parentFullPath = repository.GetNodeFullPath(destParentId);
                    if (parentFullPath == "/") parentFullPath = "";
                    int nextVersion = repository.GetNextVersionForFile(destParentId, destFileName);
                    string ext = Path.GetExtension(destFileName);
                    string nameNoExt = Path.GetFileNameWithoutExtension(destFileName);
                    string fullPathWithVersion = $"{parentFullPath}/{nameNoExt}_v{nextVersion}{ext}";

                    bool includePreview = repository.GetEffectivePhotoPreviewEnabled(destParentId);
                    bool enableCaptions = repository.GetEffectiveCaptionsEnabled(destParentId);
                    var fwdResult = await telegramService.ForwardFileAsync(
                        sourceFile.TgMessageId.Value,
                        sourceFile.TgPreviewMessageId,
                        sourceChannelId,
                        targetChannelId,
                        fullPathWithVersion,
                        includePreview: includePreview,
                        enableCaptions: enableCaptions
                    );

                    if (fwdResult != null && fwdResult.MessageId > 0)
                    {
                        repository.CreateOrUpdateFile(
                            destParentId,
                            destFileName,
                            sourceFile.Size,
                            fwdResult.MessageId,
                            fwdResult.PreviewMessageId,
                            inlineData: null,
                            lastModified: sourceFile.UpdatedAt,
                            creationDate: sourceFile.CreatedAt,
                            parts: fwdResult.Parts
                        );
                        return true;
                    }

                    return false;
                }
                else
                {
                    // Файл без сообщения в Telegram (inline data или 0-байтовый)
                    repository.CreateOrUpdateFile(
                        destParentId,
                        destFileName,
                        sourceFile.Size,
                        tgMessageId: null,
                        tgPreviewMessageId: null,
                        inlineData: sourceFile.InlineData,
                        lastModified: sourceFile.UpdatedAt,
                        creationDate: sourceFile.CreatedAt
                    );
                    return true;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("WebDAV", $"[COPY] Ошибка копирования файла '{sourceFile.Name}' -> '{destFileName}': {ex.Message}", ex);
                return false;
            }
        }

        private static async Task CopyDirectorySubtreeAsync(
            int sourceFolderId, 
            int destFolderId, 
            NodeRepository repository, 
            Services.TelegramService telegramService)
        {
            var children = repository.GetChildren(sourceFolderId);
            foreach (var child in children)
            {
                if (child.InTrash) continue;

                if (child.IsDir)
                {
                    if (repository.CreateFolder(destFolderId, child.Name))
                    {
                        var createdChildFolder = repository.GetChildren(destFolderId)
                            .FirstOrDefault(n => n.IsDir && string.Equals(n.Name, child.Name, StringComparison.OrdinalIgnoreCase));
                        if (createdChildFolder != null)
                        {
                            await CopyDirectorySubtreeAsync(child.Id, createdChildFolder.Id, repository, telegramService);
                        }
                    }
                }
                else
                {
                    await CopySingleFileAsync(child, destFolderId, child.Name, repository, telegramService);
                }
            }
        }

        public static async Task HandleLockAsync(HttpListenerContext context)
        {
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);
            
            // Генерируем уникальный токен блокировки
            string lockToken = "opaquelocktoken:" + Guid.NewGuid().ToString();
            
            // Windows требует возврата заголовка Lock-Token
            context.Response.AddHeader("Lock-Token", $"<{lockToken}>");
            context.Response.StatusCode = (int)HttpStatusCode.OK;
            context.Response.ContentType = "text/xml; charset=\"utf-8\"";

            XNamespace d = "DAV:";
            var activeLock = new XElement(d + "activelock",
                new XElement(d + "locktype", new XElement(d + "write")),
                new XElement(d + "lockscope", new XElement(d + "exclusive")),
                new XElement(d + "depth", "Infinity"),
                new XElement(d + "timeout", "Second-3600"),
                new XElement(d + "locktoken", new XElement(d + "href", lockToken)),
                new XElement(d + "lockroot", new XElement(d + "href", string.Join("/", Array.ConvertAll(path.Split('/'), Uri.EscapeDataString))))
            );

            var prop = new XElement(d + "prop",
                new XElement(d + "lockdiscovery", activeLock)
            );

            var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), prop);
            using (var ms = new MemoryStream())
            {
                doc.Save(ms);
                byte[] buffer = ms.ToArray();
                context.Response.ContentLength64 = buffer.Length;
                await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            }
        }

        public static Task HandleUnlockAsync(HttpListenerContext context)
        {
            // UNLOCK возвращает статус 204 No Content в случае успеха
            context.Response.StatusCode = (int)HttpStatusCode.NoContent;
            return Task.CompletedTask;
        }

        public static async Task HandleProppatchAsync(HttpListenerContext context, NodeRepository repository)
        {
            string localPath = context.Request.Url?.LocalPath ?? "/";
            string path = Uri.UnescapeDataString(localPath);

            string requestBody = "";
            try
            {
                using (var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding))
                {
                    requestBody = await reader.ReadToEndAsync();
                }
            }
            catch { }

            DateTime? lastModified = null;
            DateTime? creationDate = null;
            XNamespace d = "DAV:";
            var propElements = new List<XElement>();

            try
            {
                if (!string.IsNullOrEmpty(requestBody))
                {
                    var xdoc = XDocument.Parse(requestBody);
                    var setProps = xdoc.Descendants(d + "prop").Descendants();
                    foreach (var prop in setProps)
                    {
                        string localName = prop.Name.LocalName;
                        if (localName.Equals("Win32LastModifiedTime", StringComparison.OrdinalIgnoreCase) ||
                            localName.Equals("getlastmodified", StringComparison.OrdinalIgnoreCase) ||
                            localName.Equals("lastmodified", StringComparison.OrdinalIgnoreCase))
                        {
                            if (TryParseWebDavDate(prop.Value, out var dt))
                            {
                                lastModified = dt;
                            }
                            propElements.Add(new XElement(prop.Name));
                        }
                        else if (localName.Equals("Win32CreationTime", StringComparison.OrdinalIgnoreCase) ||
                                 localName.Equals("creationdate", StringComparison.OrdinalIgnoreCase))
                        {
                            if (TryParseWebDavDate(prop.Value, out var dt))
                            {
                                creationDate = dt;
                            }
                            propElements.Add(new XElement(prop.Name));
                        }
                        else
                        {
                            propElements.Add(new XElement(prop.Name));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("WebDAV", $"[PROPPATCH] Ошибка парсинга XML свойств: {ex.Message}");
            }

            if (propElements.Count == 0)
            {
                propElements.Add(new XElement(d + "getlastmodified"));
            }

            // Сохраняем извлеченные даты в базу SQLite
            if (lastModified.HasValue || creationDate.HasValue)
            {
                var node = repository.GetNodeByPath(path);
                if (node != null)
                {
                    repository.UpdateNodeTimestamps(node.Id, lastModified, creationDate);
                    AppLogger.Info("WebDAV", $"[PROPPATCH] Установлены метки времени для '{node.Name}': Модифицирован={lastModified:yyyy-MM-dd HH:mm:ss}, Создан={creationDate:yyyy-MM-dd HH:mm:ss}");
                }
            }

            context.Response.StatusCode = 207; // Multi-Status
            context.Response.ContentType = "text/xml; charset=\"utf-8\"";

            var propstat = new XElement(d + "propstat",
                new XElement(d + "prop", propElements),
                new XElement(d + "status", "HTTP/1.1 200 OK")
            );

            string escapedHref = string.Join("/", Array.ConvertAll(path.Split('/'), Uri.EscapeDataString));

            var responseElement = new XElement(d + "response",
                new XElement(d + "href", escapedHref),
                propstat
            );

            var multistatus = new XElement(d + "multistatus",
                new XAttribute(XNamespace.Xmlns + "D", d.NamespaceName),
                responseElement
            );

            var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), multistatus);
            using (var ms = new MemoryStream())
            {
                doc.Save(ms);
                byte[] buffer = ms.ToArray();
                context.Response.ContentLength64 = buffer.Length;
                await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            }
        }

        private static bool TryParseWebDavDate(string value, out DateTime result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(value)) return false;

            value = value.Trim();

            // 1. Стандартный RFC 1123 или ISO 8601 (например, "Wed, 23 Sep 2026 06:42:00 GMT" или "2026-09-23T06:42:00Z")
            if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out var dto))
            {
                result = dto.UtcDateTime;
                return true;
            }

            // 2. Локальный или системный формат
            if (DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt))
            {
                result = dt.ToUniversalTime();
                return true;
            }

            // 3. Формат Unix Timestamp
            if (long.TryParse(value, out long unixTime))
            {
                try
                {
                    if (unixTime > 100000000000L)
                        result = DateTimeOffset.FromUnixTimeMilliseconds(unixTime).UtcDateTime;
                    else if (unixTime > 0)
                        result = DateTimeOffset.FromUnixTimeSeconds(unixTime).UtcDateTime;
                    return true;
                }
                catch { }
            }

            return false;
        }
    }
}
