using System.Text.Json;
using OHelper.Core.Infrastructure;
using OHelper.Core.Models;

namespace OHelper.Core.Devices;

/// <summary>持久化用的设备记录（只存必要字段，避免把计算属性写进 JSON）。</summary>
public sealed class DeviceRecord
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string Manufacturer { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public int Port { get; set; }
    public int Channel { get; set; }
    public string MacAddress { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public bool IsPaired { get; set; }
    public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.Now;

    /// <summary>最近一次连上的时刻（null = 从没连过）。</summary>
    public DateTimeOffset? LastConnected { get; set; }

    /// <summary>累计连接次数。</summary>
    public int ConnectCount { get; set; }
}

/// <summary>
/// 设备库：发现到的设备在这里去重、持久化、供 UI 绑定。
/// 对应原版 electron-store 里的设备列表 + 最近连接记录。
/// </summary>
public sealed class DeviceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _gate = new();
    private readonly LogService _log;
    private readonly DeviceIdentityStore _identity;
    private readonly List<DeviceInfo> _devices = new();

    public DeviceStore(LogService log, DeviceIdentityStore? identities = null)
    {
        _log = log;
        _identity = identities ?? new DeviceIdentityStore(log);
        Load();

        // 上次运行留下的记录也补一次设备码：设备码由 id 派生，和「这次有没有被广播到」无关。
        foreach (var device in _devices)
        {
            ApplyIdentity(device);
        }
    }

    /// <summary>设备集合发生变化（新增/删除/状态改变）。</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<DeviceInfo> All
    {
        get
        {
            lock (_gate)
            {
                return _devices.ToList();
            }
        }
    }

    public DeviceInfo? Find(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        lock (_gate)
        {
            return _devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// 按 IP 找设备。用于「手机从 7236 连过来」时把它和 SDP 已经在列表里的那台对上号 ——
    /// 7236 只知道对端 IP，不知道 PDID，而 SDP 那台是按 PDID 建的 Id。
    /// </summary>
    /// <remarks>
    /// [!!] 必须**归一化后**再比（<see cref="PeerAddress.Same"/>）：7236 那条链路报上来的是
    /// <c>::ffff:192.168.1.10</c>，而 SDP 存的是 <c>192.168.1.10</c>，纯字符串比永远不相等 ——
    /// 于是每重启一次就多一条 <c>phone-::ffff:...</c> 记录（2026-11-03 用户反馈「同一 IP 两台设备」）。
    /// </remarks>
    public DeviceInfo? FindByAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        lock (_gate)
        {
            return FindByAddressLocked(address);
        }
    }

    private DeviceInfo? FindByAddressLocked(string address)
        => _devices.FirstOrDefault(d => PeerAddress.Same(d.Address, address));

    /// <summary>
    /// 标记「这台设备连上了」：累加次数 + 记时间 + 置为已连接 + 立即落盘。
    /// 落盘是必须的：连接历史要在**下次启动**时还排在列表第一行。
    /// </summary>
    public void MarkConnected(string id)
    {
        var device = Find(id);
        if (device is null)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        device.LastConnected = now;
        device.ConnectCount += 1;
        device.LastSeen = now;
        device.State = DeviceState.Connected;

        Changed?.Invoke(this, EventArgs.Empty);
        Save();
    }

    /// <summary>断开：状态回落成「在线」，但**保留连接历史**（它仍然是「连接过的设备」）。</summary>
    public void MarkDisconnected(string id)
    {
        var device = Find(id);
        if (device is null)
        {
            return;
        }

        if (device.State == DeviceState.Connected)
        {
            device.State = DeviceState.Online;
        }

        // 在线与否交给心跳 / SDP 探测决定，这里只负责把「已连接」摘掉
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 合并一台设备：先按 Id 匹配，再按**归一化后的地址**匹配；命中则更新，否则新增。
    /// </summary>
    /// <remarks>
    /// [!!] 地址匹配必须忽略端口、并归一化 IPv4-mapped IPv6。同一台手机在局域网里会被四条
    /// 通路各报一遍（SDP 的 <c>scp-&lt;PDID&gt;</c>、7236/10152 的 <c>::ffff:ip</c>、
    /// mDNS、SSDP），原来「Id 或 (Address,Port)」的判据分不开它们 ——
    /// 用户看到的就是「同一个 IP 两台设备」。一台设备在局域网里只会占一个 IP，
    /// 所以「同 IP 即同设备」是正确的合并键（adb 的 Address 是 serial，不参与这条规则）。
    ///
    /// 身份保留：合并时保留**更权威**的那个 Id（<c>scp-</c>/<c>adb-</c> &gt; <c>manual-</c> &gt; 其它），
    /// 这样信任名单 / 投屏确认框仍然能按 PDID 认设备，而不是退化成 <c>ip:</c> 键。
    /// </remarks>
    public DeviceInfo Upsert(DeviceInfo incoming)
    {
        DeviceInfo target;
        bool added = false;

        // 入库前就归一化：以后所有比较都只用 IPv4 文本形态
        if (PeerAddress.LooksLikeIp(incoming.Address))
        {
            incoming.Address = PeerAddress.Normalize(incoming.Address);
        }

        lock (_gate)
        {
            var existing = _devices.FirstOrDefault(d =>
                    (!string.IsNullOrEmpty(incoming.Id) && string.Equals(d.Id, incoming.Id, StringComparison.OrdinalIgnoreCase))
                    || PeerAddress.Same(d.Address, incoming.Address));

            if (existing is null)
            {
                if (string.IsNullOrEmpty(incoming.Id))
                {
                    incoming.Id = BuildId(incoming);
                }

                target = incoming;
                _devices.Add(target);
                added = true;
            }
            else
            {
                target = existing;

                // 同 IP 已经有一条「弱身份」记录（phone-ip / ssdp-USN / mdns-名字），
                // 这次来了带 PDID 的 scp- 记录 —— 把身份升级上去，别留下两条。
                if (IdentityRank(incoming.Id) > IdentityRank(target.Id)
                    && !string.IsNullOrWhiteSpace(incoming.Id))
                {
                    var previousId = target.Id;
                    target.Id = incoming.Id;
                    _log.Info("DeviceStore", $"{target.DisplayName} @ {target.Address} 的身份由 "
                                             + $"{previousId} 升级为 {incoming.Id}（同一 IP 的发现通路合并）");
                }

                if (!string.IsNullOrWhiteSpace(incoming.Name))
                {
                    // 用户重命名过的名字不要被广播里的默认名覆盖
                    if (string.IsNullOrWhiteSpace(target.Name) || target.Name == target.Address || target.Name == target.Model)
                    {
                        target.Name = incoming.Name;
                    }
                }

                if (!string.IsNullOrWhiteSpace(incoming.Model))
                {
                    target.Model = incoming.Model;
                }

                if (!string.IsNullOrWhiteSpace(incoming.Manufacturer))
                {
                    target.Manufacturer = incoming.Manufacturer;
                }

                if (!string.IsNullOrWhiteSpace(incoming.Address))
                {
                    target.Address = incoming.Address;
                }

                if (incoming.Port > 0)
                {
                    target.Port = incoming.Port;
                }

                if (!string.IsNullOrWhiteSpace(incoming.OsVersion))
                {
                    target.OsVersion = incoming.OsVersion;
                }

                if (!string.IsNullOrWhiteSpace(incoming.MacAddress))
                {
                    target.MacAddress = incoming.MacAddress;
                }

                if (!string.IsNullOrWhiteSpace(incoming.ServiceType))
                {
                    target.ServiceType = incoming.ServiceType;
                }

                if (incoming.Channel != DeviceChannel.Lan || target.Channel == DeviceChannel.Lan)
                {
                    target.Channel = incoming.Channel;
                }

                // 连接历史要合并而不是覆盖：并成一条之后，「连过几次 / 上次什么时候连的」
                // 仍然是最全的那份，列表排序不会因为合并而回到「从没连过」。
                target.ConnectCount = Math.Max(target.ConnectCount, incoming.ConnectCount);
                if (incoming.LastConnected is { } incomingConnected
                    && (target.LastConnected is null || incomingConnected > target.LastConnected))
                {
                    target.LastConnected = incomingConnected;
                }

                if (incoming.IsPaired)
                {
                    target.IsPaired = true;
                }

                if (incoming.State == DeviceState.Connected)
                {
                    target.State = DeviceState.Connected;
                }

                target.LastSeen = DateTimeOffset.Now;
                target.State = target.State == DeviceState.Connected ? DeviceState.Connected : DeviceState.Online;
            }
        }

        if (added)
        {
            _log.Info("DeviceStore", $"新增设备 {target.DisplayName} ({target.EndpointText})，来源 {target.ChannelText}");
        }

        ApplyIdentity(target);

        Changed?.Invoke(this, EventArgs.Empty);
        return target;
    }

    /// <summary>
    /// 给设备贴设备码（TOFU 身份簿里那一笔）。弱身份（只有 IP 的通路）拿不到码，
    /// 这时 <see cref="DeviceInfo.IdentityToken"/> 保持空 —— 界面上就不显示，免得把 IP 当身份。
    /// </summary>
    private void ApplyIdentity(DeviceInfo device)
    {
        try
        {
            var record = _identity.Observe(device.Id, device.Model, device.DisplayName, device.Address);
            device.IdentityToken = record?.Token ?? string.Empty;
        }
        catch (Exception ex)
        {
            _log.Exception("DeviceStore", ex, $"贴设备码失败：{device.Id}");
        }
    }

    /// <summary>
    /// Id 的「身份权威度」：数字越大越可信。合并时保留大的那个。
    /// <c>scp-</c> 是手机自报的 PDID（= SHA256(fast_pair guid) 前 12 位），<c>adb-</c> 是 USB serial；
    /// 其它（ssdp USN / mdns 实例名 / <c>phone-ip</c> / <c>manual-</c>）都只是通路自造的临时键。
    /// </summary>
    private static int IdentityRank(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return 0;
        }

        if (id.StartsWith("scp-", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("adb-", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return id.StartsWith("manual-", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
    }

    /// <summary>手动添加的设备（IP 可直接填，默认端口 10152 走手机 ONet）。</summary>
    public DeviceInfo AddManual(string address, int port, string? name = null)
    {
        var device = new DeviceInfo
        {
            Id = $"manual-{address}-{port}",
            Name = string.IsNullOrWhiteSpace(name) ? address : name!,
            Address = address,
            Port = port,
            Channel = DeviceChannel.Manual,
            State = DeviceState.Online,
            LastSeen = DateTimeOffset.Now,
        };

        return Upsert(device);
    }

    public void Remove(string id)
    {
        bool removed;
        lock (_gate)
        {
            removed = _devices.RemoveAll(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
        }

        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
            Save();
        }
    }

    /// <summary>把除指定设备外的所有设备标记为离线（心跳失败时用）。</summary>
    public void MarkOthersOffline(string keepId)
    {
        lock (_gate)
        {
            foreach (var device in _devices)
            {
                if (!string.Equals(device.Id, keepId, StringComparison.OrdinalIgnoreCase))
                {
                    device.State = DeviceState.Offline;
                }
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetState(string id, DeviceState state)
    {
        var device = Find(id);
        if (device is null)
        {
            return;
        }

        device.State = state;
        device.LastSeen = DateTimeOffset.Now;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Save()
    {
        try
        {
            List<DeviceRecord> records;
            lock (_gate)
            {
                records = _devices.Select(d => new DeviceRecord
                {
                    Id = d.Id,
                    Name = d.Name,
                    Model = d.Model,
                    Manufacturer = d.Manufacturer,
                    Address = d.Address,
                    Port = d.Port,
                    Channel = (int)d.Channel,
                    MacAddress = d.MacAddress,
                    OsVersion = d.OsVersion,
                    IsPaired = d.IsPaired,
                    LastSeen = d.LastSeen,
                    LastConnected = d.LastConnected,
                    ConnectCount = d.ConnectCount,
                }).ToList();
            }

            var json = JsonSerializer.Serialize(records, JsonOptions);
            AtomicFile.WriteAllText(AppPaths.DevicesFile, json);
        }
        catch (Exception ex)
        {
            _log.Exception("DeviceStore", ex, "保存设备库失败");
        }
    }

    private void Load()
    {
        var deduped = 0;

        try
        {
            if (!File.Exists(AppPaths.DevicesFile))
            {
                return;
            }

            var json = File.ReadAllText(AppPaths.DevicesFile);
            var records = JsonSerializer.Deserialize<List<DeviceRecord>>(json, JsonOptions);
            if (records is null)
            {
                return;
            }

            lock (_gate)
            {
                foreach (var record in records)
                {
                    _devices.Add(new DeviceInfo
                    {
                        Id = record.Id,
                        Name = record.Name,
                        Model = record.Model,
                        Manufacturer = record.Manufacturer,
                        // 老数据里可能存着 ::ffff:a.b.c.d（7236 上报的形态）——
                        // 载入时统一成 IPv4 文本，后续的地址比较才对得上。
                        Address = PeerAddress.Normalize(record.Address),
                        Port = record.Port,
                        Channel = (DeviceChannel)record.Channel,
                        MacAddress = record.MacAddress,
                        OsVersion = record.OsVersion,
                        IsPaired = record.IsPaired,
                        LastSeen = record.LastSeen,
                        LastConnected = record.LastConnected,
                        ConnectCount = record.ConnectCount,
                        // 上次运行留下的设备在重新发现前都是离线
                        State = DeviceState.Offline,
                    });
                }

                // 历史库里已经存在的重复项（同一 IP 两条）就地并掉，并把结果落盘 ——
                // 否则用户每次启动都会看到同一台手机出现两次。
                deduped = DedupeByAddressLocked();
            }

            _log.Info("DeviceStore", $"已载入 {records.Count} 台历史设备"
                                     + (deduped > 0 ? $"（并掉 {deduped} 条同一 IP 的重复记录）" : string.Empty));

            if (deduped > 0)
            {
                Save();
            }
        }
        catch (Exception ex)
        {
            _log.Exception("DeviceStore", ex, "读取设备库失败");
        }
    }

    /// <summary>
    /// 把「同一个 IP 的多条记录」并成一条（**必须在 <see cref="_gate"/> 内调用**）。
    ///
    /// <para>典型来源：老版本按字符串比地址，<c>::ffff:192.168.1.10</c> 与 <c>192.168.1.10</c>
    /// 各自建了一条记录。留着它们会让用户看到「同一台设备两台」，而且信任名单/投屏确认
    /// 也会在不同记录之间来回退化成 <c>ip:</c> 键。</para>
    ///
    /// <para>存活者选「身份最权威」的那条（<c>scp-</c> &gt; <c>manual-</c> &gt; 其它），
    /// 并把历史（连接次数 / 上次连接 / 名字 / 配对标记）合并进去。</para>
    /// </summary>
    /// <returns>被并掉的记录条数（0 = 没有重复）。</returns>
    private int DedupeByAddressLocked()
    {
        var removed = 0;

        var groups = _devices
            .Where(d => PeerAddress.LooksLikeIp(d.Address))
            .GroupBy(d => PeerAddress.Normalize(d.Address), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();

        foreach (var group in groups)
        {
            var ordered = group
                .OrderByDescending(d => IdentityRank(d.Id))
                .ThenByDescending(d => d.ConnectCount)
                .ThenByDescending(d => d.LastSeen)
                .ToList();

            var keep = ordered[0];

            foreach (var other in ordered.Skip(1))
            {
                keep.ConnectCount = Math.Max(keep.ConnectCount, other.ConnectCount);

                if (other.LastConnected is { } otherConnected
                    && (keep.LastConnected is null || otherConnected > keep.LastConnected))
                {
                    keep.LastConnected = otherConnected;
                }

                if (other.LastSeen > keep.LastSeen)
                {
                    keep.LastSeen = other.LastSeen;
                }

                if (string.IsNullOrWhiteSpace(keep.Name) && !string.IsNullOrWhiteSpace(other.Name))
                {
                    keep.Name = other.Name;
                }

                if (string.IsNullOrWhiteSpace(keep.Model) && !string.IsNullOrWhiteSpace(other.Model))
                {
                    keep.Model = other.Model;
                }

                if (string.IsNullOrWhiteSpace(keep.Manufacturer) && !string.IsNullOrWhiteSpace(other.Manufacturer))
                {
                    keep.Manufacturer = other.Manufacturer;
                }

                if (keep.Port <= 0 && other.Port > 0)
                {
                    keep.Port = other.Port;
                }

                if (keep.Channel != DeviceChannel.Lan && other.Channel == DeviceChannel.Lan)
                {
                    keep.Channel = other.Channel;
                }

                keep.IsPaired |= other.IsPaired;

                _log.Info("DeviceStore", $"同一 IP {keep.Address} 有两条记录，已合并："
                                         + $"保留 {keep.Id}（连接 {keep.ConnectCount} 次），"
                                         + $"丢弃 {other.Id}（连接 {other.ConnectCount} 次）");

                _devices.Remove(other);
                removed++;
            }
        }

        return removed;
    }

    private static string BuildId(DeviceInfo device)
    {
        if (!string.IsNullOrWhiteSpace(device.MacAddress))
        {
            return device.MacAddress.Replace(":", string.Empty).ToLowerInvariant();
        }

        if (!string.IsNullOrWhiteSpace(device.Address))
        {
            return $"{device.Address}-{device.Port}";
        }

        return Guid.NewGuid().ToString("N");
    }
}
