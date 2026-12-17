// ─── OConnect / OConnect.Core / 设备身份簿（TOFU）───────────────────────────
//
// 【解决什么问题】
//   设备库按「Id 相同 或 IP 相同」合并，会话认领也只看 IP（AppHost.OnPeerPaired）。
//   于是换 WiFi / DHCP 换地址 / 同网段 IP 被复用，就会出现「同一台手机两条记录」，
//   严重时把 A 的连接历史、信任状态记到 B 头上。
//
// 【这一层做什么】
//   TOFU = Trust On First Use：对**有稳定自报 id**的设备（scp-<PDID> / adb-<serial>）
//   第一次见到时记一笔（首次时间、首次来源地址、型号、名字），并派生一个给人看/给人念的设备码
//   （如 K7F-2Q9）。之后任何通路报来同一个 id 都算同一台，设备码不变 —— 与 IP 无关。
//
// 【必须知道的边界】
//   · 设备码是**标识**，不是**认证**。协议里没有签名也没有证书（见
//     docs/分析-设备身份与唯一性-2026-11-02.md），PDID 本身也是对端自报、可以伪造。
//     这个码的作用是「同一台认得出、两台分得清、日志里能对上」，不是准入判定。
//   · 弱身份（phone-<ip> / ssdp-USN / mdns-名字 / manual-<ip>:<port>）不建记录：
//     按它们记账等于把 IP 伪装成身份，正是要避免的那件事。
//   · 设备码由 id 稳定派生（SHA256 → 6 位易读字符），文件丢了也能算出同一个码；
//     落盘只为记「首次见到 / 见过几次 / 从哪来」这些历史。
// ──────────────────────────────────────────────────────────────────────────────

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.Devices;

/// <summary>一台设备的身份记录（TOFU 第一条）。</summary>
public sealed class DeviceIdentityRecord
{
    /// <summary>对端自报的稳定 id，原样保存：<c>scp-&lt;PDID&gt;</c> 或 <c>adb-&lt;serial&gt;</c>。</summary>
    public string ProtocolId { get; set; } = string.Empty;

    /// <summary>设备码，形如 <c>K7F-2Q9</c>。由 <see cref="ProtocolId"/> 稳定派生。</summary>
    public string Token { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>第一次见到它时报上来的地址（只作历史参考，不参与身份判定）。</summary>
    public string FirstAddress { get; set; } = string.Empty;

    public string LastAddress { get; set; } = string.Empty;

    public DateTimeOffset FirstSeenAt { get; set; }

    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>「见到几次」按出现轮次算（5 分钟内重复广播算同一次），不是广播条数。</summary>
    public int SeenCount { get; set; }

    /// <summary>一句给人看的话，UI/确认框直接用。</summary>
    public string Summary => SeenCount <= 1
        ? $"设备码 {Token} · 首次见到"
        : $"设备码 {Token} · 第 {SeenCount} 次见到（首次 {FirstSeenAt:MM-dd HH:mm}，来自 {FirstAddress}）";
}

/// <summary>
/// 设备身份簿（<c>config/device_identities.json</c>）。线程安全；只认强身份 id。
/// </summary>
public sealed class DeviceIdentityStore
{
    /// <summary>去掉容易看错的 0/O/1/I，保证能在电话里念清楚。</summary>
    private const string TokenAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    /// <summary>多久算「又出现了一次」，用来压掉每 20 秒一轮的广播噪声。</summary>
    private static readonly TimeSpan SightWindow = TimeSpan.FromMinutes(5);

    /// <summary>两次落盘的最小间隔，避免发现包每轮都写盘。</summary>
    private static readonly TimeSpan SaveThrottle = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private readonly LogService _log;
    private readonly List<DeviceIdentityRecord> _records = new();
    private DateTimeOffset _lastSaveAt = DateTimeOffset.MinValue;

    public DeviceIdentityStore(LogService log)
    {
        _log = log;
        Load();
    }

    public static string FilePath => Path.Combine(AppPaths.ConfigDirectory, "device_identities.json");

    /// <summary>全部记录（首次见到时间倒序，UI 可直接绑）。</summary>
    public IReadOnlyList<DeviceIdentityRecord> All
    {
        get
        {
            lock (_gate)
            {
                return _records
                    .OrderByDescending(r => r.FirstSeenAt)
                    .Select(Clone)
                    .ToList();
            }
        }
    }

    /// <summary>按 id 找记录（对 <c>scp-</c>/<c>adb-</c> 大小写不敏感）。</summary>
    public DeviceIdentityRecord? Find(string? protocolId)
    {
        var id = Normalize(protocolId);
        if (id.Length == 0)
        {
            return null;
        }

        lock (_gate)
        {
            var record = _records.FirstOrDefault(r => string.Equals(r.ProtocolId, id, StringComparison.OrdinalIgnoreCase));
            return record is null ? null : Clone(record);
        }
    }

    /// <summary>这台设备是不是第一次见到（没有记录就算首次；弱身份一律返回 false）。</summary>
    public bool IsFirstSight(string? protocolId)
    {
        var id = Normalize(protocolId);
        if (id.Length == 0)
        {
            return false;
        }

        lock (_gate)
        {
            return !_records.Any(r => string.Equals(r.ProtocolId, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// 观察一台设备：没记录就新建（首次见到，写日志），有就更新上次见到的时间和地址。
    /// 弱身份（只有 IP 之类）返回 <c>null</c> —— 不拿 IP 当身份。
    /// </summary>
    public DeviceIdentityRecord? Observe(string? protocolId, string? model, string? name, string? address)
    {
        var id = Normalize(protocolId);
        if (id.Length == 0)
        {
            return null;
        }

        var now = DateTimeOffset.Now;
        var addr = address?.Trim() ?? string.Empty;

        lock (_gate)
        {
            var record = _records.FirstOrDefault(r => string.Equals(r.ProtocolId, id, StringComparison.OrdinalIgnoreCase));
            var isNew = record is null;

            if (record is null)
            {
                record = new DeviceIdentityRecord
                {
                    ProtocolId = id,
                    Token = DeriveToken(id),
                    FirstSeenAt = now,
                    FirstAddress = addr,
                    SeenCount = 1,
                };
                _records.Add(record);
            }
            else
            {
                if (now - record.LastSeenAt > SightWindow)
                {
                    record.SeenCount += 1;
                }

                if (string.IsNullOrEmpty(record.Token))
                {
                    record.Token = DeriveToken(id);
                }
            }

            record.LastSeenAt = now;
            if (addr.Length > 0)
            {
                record.LastAddress = addr;
            }

            if (!string.IsNullOrWhiteSpace(model))
            {
                record.Model = model.Trim();
            }

            // 名字只补空、不覆盖用户改过的：设备库那边已经做过一次同样的取舍。
            if (record.Name.Length == 0 && !string.IsNullOrWhiteSpace(name))
            {
                record.Name = name.Trim();
            }

            SaveLocked(force: isNew);

            if (isNew)
            {
                _log.Info("Identity",
                    $"首次见到 {DisplayOf(record)}（{record.ProtocolId}）→ 设备码 {record.Token}"
                    + (addr.Length > 0 ? $"，来自 {addr}" : string.Empty));
            }

            return Clone(record);
        }
    }

    /// <summary>
    /// 由稳定 id 派生设备码：<c>SHA256(前缀 + id)</c> 取前 6 个字符映射到易读字母表，形如 <c>K7F-2Q9</c>。
    /// 同一台设备永远同一个码，文件丢了也不影响。
    /// </summary>
    public static string DeriveToken(string protocolId)
    {
        var id = Normalize(protocolId);
        if (id.Length == 0)
        {
            return string.Empty;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("oconnect-device-identity|" + id));
        var chars = new char[6];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = TokenAlphabet[hash[i] % TokenAlphabet.Length];
        }

        return $"{new string(chars, 0, 3)}-{new string(chars, 3, 3)}";
    }

    /// <summary>只认稳定自报 id：<c>scp-&lt;PDID&gt;</c> / <c>adb-&lt;serial&gt;</c>。其它一律视作弱身份。</summary>
    public static string Normalize(string? protocolId)
    {
        if (string.IsNullOrWhiteSpace(protocolId))
        {
            return string.Empty;
        }

        var id = protocolId.Trim().ToLowerInvariant();
        return id.StartsWith("scp-", StringComparison.Ordinal) || id.StartsWith("adb-", StringComparison.Ordinal)
            ? id
            : string.Empty;
    }

    private static string DisplayOf(DeviceIdentityRecord record)
        => !string.IsNullOrWhiteSpace(record.Model)
            ? $"{record.Model}{(record.Name.Length > 0 && record.Name != record.Model ? $"（{record.Name}）" : string.Empty)}"
            : (record.Name.Length > 0 ? record.Name : record.ProtocolId);

    private static DeviceIdentityRecord Clone(DeviceIdentityRecord record) => new()
    {
        ProtocolId = record.ProtocolId,
        Token = record.Token,
        Model = record.Model,
        Name = record.Name,
        FirstAddress = record.FirstAddress,
        LastAddress = record.LastAddress,
        FirstSeenAt = record.FirstSeenAt,
        LastSeenAt = record.LastSeenAt,
        SeenCount = record.SeenCount,
    };

    private void Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path))
            {
                return;
            }

            var records = JsonSerializer.Deserialize<List<DeviceIdentityRecord>>(File.ReadAllText(path), JsonOptions);
            if (records is null)
            {
                return;
            }

            lock (_gate)
            {
                _records.Clear();
                foreach (var record in records.Where(r => Normalize(r.ProtocolId).Length > 0))
                {
                    record.ProtocolId = Normalize(record.ProtocolId);
                    if (string.IsNullOrEmpty(record.Token))
                    {
                        record.Token = DeriveToken(record.ProtocolId);
                    }

                    _records.Add(record);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Exception("Identity", ex, "读取 device_identities.json 失败（按空名单继续）");
        }
    }

    private void SaveLocked(bool force)
    {
        if (!force && DateTimeOffset.Now - _lastSaveAt < SaveThrottle)
        {
            return;
        }

        try
        {
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(_records, JsonOptions));
            _lastSaveAt = DateTimeOffset.Now;
        }
        catch (Exception ex)
        {
            _log.Exception("Identity", ex, "写入 device_identities.json 失败");
        }
    }
}