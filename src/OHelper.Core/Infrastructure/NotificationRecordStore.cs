using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using OHelper.Core.Models;

namespace OHelper.Core.Infrastructure;

/// <summary>
/// 通知记录：把通知的文本内容（不含图标）加密后追加到 <c>data\notifications\record-*.bin</c>。
///
/// <list type="bullet">
/// <item>每条记录单独一样 AES-256-GCM（nonce 12B + tag 16B），密文整行 base64 后追加，
/// 所以追加是 O(1)，不需要为一条新通知重写整个分段文件。</item>
/// <item>单段写满 512 KB 就换新段；最多保留 <see cref="MaxSegments"/> 段（约 1 MB），
/// 写满下一段时删最旧的整段（只做整段淘汰，不做行级裁剪）。</item>
/// <item>密钥：首次使用时随机生成 32 字节，用 Windows DPAPI（当前用户）保护后存
/// <c>notifications\key.dat</c>（和受信任设备名单同一个思路）。换机器/删掉密钥后旧记录
/// 解不开直接跳过，不影响程序运行。</item>
/// <item>写入走内存队列 + 合并写：攒够 <see cref="FlushBatchSize"/> 条或等
/// <see cref="FlushDelayMs"/> 毫秒再一次性写盘，避免手机刷屏时频繁开关文件；
/// 退出时由宿主调用 <see cref="Flush"/> 补写。</item>
/// <item>列表判重用的 key（<see cref="NotificationKeys.ContentKey"/>）随记录一起保存，
/// 启动加载时交回调用方填进判重集合，手机每 10 秒重推快照不会重复记录。</item>
/// </list>
/// </summary>
public static class NotificationRecordStore
{
    /// <summary>单段文件大小上限（写入前的明文密文行按 base64 文本字节算）。</summary>
    public const int SegmentMaxBytes = 512 * 1024;

    /// <summary>最多保留的分段数：2 段 ≈ 1 MB。</summary>
    public const int MaxSegments = 2;

    /// <summary>合并写：攒够这么多条立即写盘。</summary>
    public const int FlushBatchSize = 20;

    /// <summary>合并写：最多等这么久再写盘（毫秒）。</summary>
    public const int FlushDelayMs = 1000;

    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private const string SegmentPrefix = "record-";
    private const string SegmentSuffix = ".bin";
    private const string KeyFileName = "key.dat";

    private static readonly byte[] KeyEntropy = Encoding.UTF8.GetBytes("OHelper.notifications.v1");

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // [!] 中文不能转义成 \uXXXX（6 字节/字），否则 512 KB 分段容量会缩水到三分之一。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly object Gate = new();
    private static readonly List<string> Pending = new();
    private static System.Threading.Timer? _flushTimer;
    private static byte[]? _key;

    private static string DirectoryPath => AppPaths.NotificationDirectory;

    private static string KeyFilePath => Path.Combine(DirectoryPath, KeyFileName);

    /// <summary>
    /// 追加一条通知记录（先入内存队列，合并写盘）。<paramref name="noticeKey"/> 是列表判重 key。
    /// 失败时静默放弃：记录不能影响通知本身。
    /// </summary>
    public static void Append(NotificationItem item, string noticeKey)
    {
        if (item is null)
        {
            return;
        }

        lock (Gate)
        {
            var key = EnsureKeyLocked();
            if (key is null)
            {
                return;
            }

            var json = JsonSerializer.Serialize(RecordLine.From(item, noticeKey), JsonOptions);
            var line = EncryptLine(json, key);
            if (line is null)
            {
                return;
            }

            Pending.Add(line);
            if (Pending.Count >= FlushBatchSize)
            {
                FlushLocked();
                return;
            }

            if (_flushTimer is null)
            {
                _flushTimer = new System.Threading.Timer(_ => Flush(), null, FlushDelayMs, Timeout.Infinite);
            }
            else
            {
                _flushTimer.Change(FlushDelayMs, Timeout.Infinite);
            }
        }
    }

    /// <summary>把队列里攒着的记录立刻写盘（退出前 / 清空前调用）。</summary>
    public static void Flush()
    {
        lock (Gate)
        {
            _flushTimer?.Dispose();
            _flushTimer = null;
            FlushLocked();
        }
    }

    /// <summary>
    /// 读取全部现存分段的记录，按「旧 → 新」返回。
    /// 条目带判重 key；解不开/损坏的行直接跳过。
    /// </summary>
    public static List<(NotificationItem Item, string Key)> Load()
    {
        var results = new List<(NotificationItem Item, string Key)>();

        lock (Gate)
        {
            FlushLocked();

            var key = TryLoadKeyLocked();
            if (key is null)
            {
                return results;
            }

            foreach (var segment in ListSegmentsLocked())
            {
                string[] lines;
                try
                {
                    lines = File.ReadAllLines(segment.Path, Encoding.UTF8);
                }
                catch
                {
                    continue;
                }

                foreach (var raw in lines)
                {
                    var line = raw.Trim();
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    var json = DecryptLine(line, key);
                    if (json is null)
                    {
                        continue;
                    }

                    RecordLine? record;
                    try
                    {
                        record = JsonSerializer.Deserialize<RecordLine>(json, JsonOptions);
                    }
                    catch
                    {
                        continue;
                    }

                    if (record is null)
                    {
                        continue;
                    }

                    results.Add((record.ToItem(), record.Key));
                }
            }
        }

        return results;
    }

    /// <summary>清空全部通知记录（删分段文件，保留密钥文件，后续记录继续可用）。</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Pending.Clear();
            _flushTimer?.Dispose();
            _flushTimer = null;

            try
            {
                foreach (var segment in ListSegmentsLocked())
                {
                    File.Delete(segment.Path);
                }
            }
            catch
            {
                // 删不掉不影响后续记录
            }
        }
    }

    private static void FlushLocked()
    {
        if (Pending.Count == 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(DirectoryPath);

            var segments = ListSegmentsLocked();
            var nextIndex = segments.Count == 0 ? 1 : segments[^1].Index + 1;
            var currentPath = segments.Count == 0 ? SegmentPath(1) : segments[^1].Path;
            var currentSize = segments.Count == 0 ? 0L : new FileInfo(currentPath).Length;

            var buffer = new StringBuilder();
            foreach (var line in Pending)
            {
                var bytes = Utf8NoBom.GetByteCount(line) + 1;
                if (currentSize > 0 && currentSize + bytes > SegmentMaxBytes)
                {
                    if (buffer.Length > 0)
                    {
                        File.AppendAllText(currentPath, buffer.ToString(), Utf8NoBom);
                        buffer.Clear();
                    }

                    currentPath = SegmentPath(nextIndex++);
                    currentSize = 0;
                }

                buffer.Append(line).Append('\n');
                currentSize += bytes;
            }

            if (buffer.Length > 0)
            {
                File.AppendAllText(currentPath, buffer.ToString(), Utf8NoBom);
            }

            Pending.Clear();
            PruneSegmentsLocked();
        }
        catch
        {
            // 磁盘满/被占用：丢掉这一批，不阻塞通知；下次通知还能继续写
            Pending.Clear();
        }
    }

    private static void PruneSegmentsLocked()
    {
        var segments = ListSegmentsLocked();
        for (var i = 0; i < segments.Count - MaxSegments; i++)
        {
            try
            {
                File.Delete(segments[i].Path);
            }
            catch
            {
                // 删不掉下次再删
            }
        }
    }

    private static List<(int Index, string Path)> ListSegmentsLocked()
    {
        var result = new List<(int Index, string Path)>();
        try
        {
            if (!Directory.Exists(DirectoryPath))
            {
                return result;
            }

            foreach (var path in Directory.GetFiles(DirectoryPath, SegmentPrefix + "*" + SegmentSuffix))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!name.StartsWith(SegmentPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (int.TryParse(name[SegmentPrefix.Length..], out var index))
                {
                    result.Add((index, path));
                }
            }
        }
        catch
        {
            // 目录读不了就当作没有
        }

        result.Sort((a, b) => a.Index.CompareTo(b.Index));
        return result;
    }

    private static string SegmentPath(int index)
        => Path.Combine(DirectoryPath, $"{SegmentPrefix}{index:000000}{SegmentSuffix}");

    private static byte[]? EnsureKeyLocked()
    {
        if (_key is not null)
        {
            return _key;
        }

        var existing = TryLoadKeyLocked();
        if (existing is not null)
        {
            _key = existing;
            return _key;
        }

        try
        {
            var created = RandomNumberGenerator.GetBytes(KeySize);
            Directory.CreateDirectory(DirectoryPath);
            var protectedBytes = ProtectedData.Protect(created, KeyEntropy, DataProtectionScope.CurrentUser);
            AtomicFile.WriteAllBytes(KeyFilePath, protectedBytes);
            _key = created;
            return _key;
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? TryLoadKeyLocked()
    {
        try
        {
            if (!File.Exists(KeyFilePath))
            {
                return null;
            }

            var raw = ProtectedData.Unprotect(
                File.ReadAllBytes(KeyFilePath), KeyEntropy, DataProtectionScope.CurrentUser);
            return raw.Length == KeySize ? raw : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? EncryptLine(string plain, byte[] key)
    {
        try
        {
            var plainBytes = Utf8NoBom.GetBytes(plain);
            var blob = new byte[NonceSize + TagSize + plainBytes.Length];
            RandomNumberGenerator.Fill(blob.AsSpan(0, NonceSize));

            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(
                blob.AsSpan(0, NonceSize),
                plainBytes,
                blob.AsSpan(NonceSize + TagSize, plainBytes.Length),
                blob.AsSpan(NonceSize, TagSize));

            return Convert.ToBase64String(blob);
        }
        catch
        {
            return null;
        }
    }

    private static string? DecryptLine(string line, byte[] key)
    {
        try
        {
            var blob = Convert.FromBase64String(line);
            if (blob.Length < NonceSize + TagSize)
            {
                return null;
            }

            var cipher = blob.AsSpan(NonceSize + TagSize);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(
                blob.AsSpan(0, NonceSize),
                cipher,
                blob.AsSpan(NonceSize, TagSize),
                plain);

            return Utf8NoBom.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>落盘的记录行（只存文本字段，图标不存）。</summary>
    private sealed class RecordLine
    {
        // 显式公开无参构造：STJ 反射反序列化需要能调用的公共构造函数
        public RecordLine()
        {
        }

        public string Id { get; set; } = string.Empty;

        public string Key { get; set; } = string.Empty;

        public string? SourceKey { get; set; }

        public string AppName { get; set; } = string.Empty;

        public string PackageName { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Text { get; set; } = string.Empty;

        public string DeviceId { get; set; } = string.Empty;

        public DateTimeOffset PostedAt { get; set; }

        public bool IsRead { get; set; }

        public static RecordLine From(NotificationItem item, string key) => new()
        {
            Id = item.Id,
            Key = key,
            SourceKey = item.SourceKey,
            AppName = item.AppName,
            PackageName = item.PackageName,
            Title = item.Title,
            Text = item.Text,
            DeviceId = item.DeviceId,
            PostedAt = item.PostedAt,
            IsRead = item.IsRead,
        };

        public NotificationItem ToItem() => new()
        {
            Id = string.IsNullOrEmpty(Id) ? Guid.NewGuid().ToString("N") : Id,
            SourceKey = SourceKey,
            AppName = AppName,
            PackageName = PackageName,
            Title = Title,
            Text = Text,
            DeviceId = DeviceId,
            PostedAt = PostedAt,
            IsRead = IsRead,
        };
    }
}
