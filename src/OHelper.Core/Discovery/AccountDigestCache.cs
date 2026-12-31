// ─── OHelper/ OHelper.Core / 同账号摘要（AD）缓存 ────────────────
//
// 【这个类是干什么的】
//   OPPO 的发现报文（SDP，TCP/UDP 10150）里有一个 `AD:` 头，官方叫 account digest，
//   是「同账号摘要」，6 个十六进制字符（实测本账号 = `a1b2c3`，未登录 = `fa428b`）。
//   对端（手机）收到广播时会拿它和自己的比，不同就直接丢弃：
//
//       Discard sdp/senseless different account_digest=       （官方 daemon 原话）
//
//   手机侧对应实现是 `pp/e.java`（LanAdvAccountDigestFilter）：
//       `!remote.ad.equals(local.ad)` ⇒ `The remote and local AccountDigest are different.`
//   是**严格相等**，不是前缀/包含。
//
// 【AD 是「账号」的属性，不是「设备」的属性 —— 换手机/换账号的关键】
//   实测三台不同设备登录同一个 OPPO 账号，AD 都是 `A1B2C3`；换账号就变成另一个值。
//   所以：
//     · 换手机、账号不变  ⇒ AD 不变，旧值继续有效；
//     · 换账号（哪怕还是同一台手机）⇒ AD 必变，**必须跟着变**，否则我们的 ANNOUNCE /
//       SENSELESS 会被对端按 `different account_digest` 全部丢弃，表现是
//       「探测一直在发、SENSELESS-ACK 永远不来」。
//
//   早期版本只存**一个**全局值，并且「不跟别的设备抖」是硬冻结 ⇒ 换账号后那个旧值
//   再也改不掉，等于把自己钉死在旧账号上。现在改成**按设备多槽**：
//     · 每台设备（按 deviceId）各存一份学到的 AD，`peer_account.json` 里是一个数组；
//     · **同一台设备的 AD 变了 = 这台机器换了账号** ⇒ 立刻采纳、覆盖它自己那一槽、落盘；
//     · 不同设备 AD 不同 = 局域网里有两个账号 ⇒ 各存各的，单播给谁就带谁的值
//       （ScpDiscovery 的 `_adByAddress` / `DigestFor`），全局值只用于组播兜底；
//     · 全局值默认取「第一次学到的」，一旦某台设备**真的 accept 了我们**，就切到那台
//       （`MarkCurrent`）—— 「我正在用哪台手机」由实际连接结果说了算，不靠猜。
//
// 【为什么 AD 错也还能连上（别把这条忘掉）】
//   手机只在 **UDP 报文** 这一层比对 AD（`pp/e.java` 属于 LanAdvertiser 的过滤器链）。
//   10152 的 SCP 连接与 accept 判定里**完全不看账号**：
//   `zf/l.java`、`sg/f1.java`、`sg/g0.java`（onInteractResult）、`zf/i0.java` 里
//   `account` 零命中，只看 `keyType` / `linkType`。
//   ⇒ AD 只决定「对面认不认我们是同账号」（决定 SENSELESS-ACK 与设备是否出现在手机列表里），
//     不决定「能不能连上」。换账号后即使 AD 一时没学到，直连依然是通的。
//
// 【我们的做法：学会它，别算它】
//   对方本来就会**明文广播自己的 AD**（`ANNOUNCE` / `AgentOnline{ account_digest }`）。
//   既然要连的就是这台手机，把它的 AD 原样回显到我们自己的 ANNOUNCE 里，
//   对端比对时就会认为「同账号」，不需要知道算法。
//
// 【为什么不转大小写】手机侧发的是 `A1B2C3`（大写）、PC 侧是 `a1b2c3`，
//   我们**原样回显**学到的字节，避免在对方可能大小写敏感时踩坑。
//
// 【局限，必须知道】
//   1. 这是「回显」不是「计算」，所以第一次运行、还没收到任何对端广播时 AD 是空的。
//      落盘就是为了让第二次启动后第一轮广播就带上，不再有空窗。
//   2. 地址（IP）会变（DHCP）：条目同时按 deviceId 和 address 建索引，地址变了也还能
//      对回原来那台设备；只有 deviceId 也拿不到时才会回落到全局值。
//   3. 如果对端不是靠 AD 判定同账号（例如还要求云端注册过），这条依然不成立，
//      那就得回到 NDSF 那条重路（报告 §6 方案 B）。
// ──────────────────────────────────────────────────────────────────────────────

using System.Text.Json;
using OHelper.Core.Infrastructure;

namespace OHelper.Core.Discovery;

/// <summary>把从对端学到的 <c>AD</c>（同账号摘要）按设备记下来，供下次广播直接使用。</summary>
public sealed class AccountDigestCache
{
    /// <summary>一台设备学到的一条 AD。</summary>
    public sealed class Entry
    {
        /// <summary>对端 onet/scp 的 deviceId（12 位 hex，手机的 PDID）。</summary>
        public string DeviceId { get; set; } = string.Empty;

        /// <summary>6 位十六进制，原样保留对端的大小写。</summary>
        public string Digest { get; set; } = string.Empty;

        /// <summary>最近一次看到它的地址（DHCP 换 IP 后会更新；仅用于按地址查表）。</summary>
        public string? Address { get; set; }

        public DateTimeOffset LearnedAt { get; set; }
    }

    private readonly LogService _log;

    /// <summary>deviceId → 条目。deviceId 缺失时用 <c>addr:&lt;ip&gt;</c> 当 key。</summary>
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _gate = new();

    public AccountDigestCache(LogService log)
    {
        _log = log;
        Load();
    }

    /// <summary>落盘路径。</summary>
    public static string FilePath => Path.Combine(AppPaths.ConfigDirectory, "peer_account.json");

    /// <summary>当前用于**组播兜底**的 AD（6 位十六进制）；从未学到过则为 <c>null</c>。</summary>
    public string? Current { get; private set; }

    /// <summary>全局值是从哪台设备学来的（<see cref="Current"/> 的主人）。</summary>
    public string? CurrentDeviceId { get; private set; }

    /// <summary>已学到的全部条目（快照，供启动时回填地址表）。</summary>
    public IReadOnlyList<Entry> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.Values
                    .Select(e => new Entry
                    {
                        DeviceId = e.DeviceId,
                        Digest = e.Digest,
                        Address = e.Address,
                        LearnedAt = e.LearnedAt,
                    })
                    .ToList();
            }
        }
    }

    /// <summary>
    /// 记录某台设备广播里的 AD。
    ///
    /// <para><b>同一台设备的 AD 变了 = 这台机器换了账号</b>，直接采纳并落盘（这是本版的核心修正）。
    /// 不同设备各存一槽，互不覆盖。</para>
    /// </summary>
    /// <returns>全局值是否因此变化。</returns>
    public bool Learn(string? deviceId, string? digest, string? address = null)
    {
        if (!LooksValid(digest))
        {
            return false;
        }

        // 手机报大写、别的设备报小写，统一大写再比，避免同一个值被当成「变了」
        var value = digest!.ToUpperInvariant();
        address = Normalize(address);
        var key = string.IsNullOrWhiteSpace(deviceId)
            ? "addr:" + (address ?? "?")
            : deviceId!.Trim();

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                var switched = !string.Equals(existing.Digest, value, StringComparison.OrdinalIgnoreCase);
                var addressChanged = !string.Equals(existing.Address, address, StringComparison.OrdinalIgnoreCase);

                if (!switched && !addressChanged)
                {
                    return false;
                }

                var previous = existing.Digest;
                existing.Digest = value;
                existing.Address = address ?? existing.Address;
                existing.LearnedAt = DateTimeOffset.UtcNow;

                // 换账号：这台设备就是全局值的主人时，全局必须跟着变；否则组播还会带旧账号。
                var takeOver = switched
                               && (Current is null
                                   || string.Equals(CurrentDeviceId, key, StringComparison.OrdinalIgnoreCase));
                if (takeOver)
                {
                    Current = value;
                    CurrentDeviceId = key;
                }

                Save();

                if (switched)
                {
                    _log.Debug("Discovery",
                        $"设备 {key} 的同账号摘要 AD 变了：{previous} → {value}"
                        + (takeOver ? "（它就是当前主账号，全局值已跟着换）" : "（另一台设备/另一个账号，只更新它自己那一槽）")
                        + " —— 换账号后 SENSELESS/ANNOUNCE 必须带新值，否则对端按 different account_digest 丢弃");
                }

                return takeOver;
            }

            _entries[key] = new Entry
            {
                DeviceId = key,
                Digest = value,
                Address = address,
                LearnedAt = DateTimeOffset.UtcNow,
            };

            var adopted = Current is null;
            if (adopted)
            {
                Current = value;
                CurrentDeviceId = key;
            }

            Save();

            _log.Debug("Discovery",
                $"学到同账号摘要 AD={value}（设备 {key}，地址 {address ?? "?"}"
                + (adopted ? "，已作为全局值" : "，仅用于单播给这台设备") + "）");
            return adopted;
        }
    }

    /// <summary>把某台设备设为「当前主账号」—— 它 accept 过我们，说明这就是在用的那台。</summary>
    public void MarkCurrent(string? deviceId, string? address = null)
    {
        address = Normalize(address);
        lock (_gate)
        {
            Entry? entry = null;
            if (!string.IsNullOrWhiteSpace(deviceId) && _entries.TryGetValue(deviceId!.Trim(), out var byId))
            {
                entry = byId;
            }

            // accept 回调只带 IP（OnetChannel.InteractAccepted 的签名就是这么定的），
            // 所以 deviceId 为空时按地址反查 —— 条目里记着最近一次看到它的地址。
            if (entry is null && address is { Length: > 0 })
            {
                entry = _entries.Values.FirstOrDefault(
                    e => string.Equals(e.Address, address, StringComparison.OrdinalIgnoreCase));
            }

            if (entry is null)
            {
                return;
            }

            if (string.Equals(CurrentDeviceId, entry.DeviceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Current, entry.Digest, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Current = entry.Digest;
            CurrentDeviceId = entry.DeviceId;
            Save();
            _log.Debug("Discovery", $"当前主账号摘要切到 AD={entry.Digest}（设备 {entry.DeviceId} 已 accept）");
        }
    }

    /// <summary>按 deviceId 查它自己的 AD。</summary>
    public string? DigestForDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        lock (_gate)
        {
            return _entries.TryGetValue(deviceId.Trim(), out var entry) ? entry.Digest : null;
        }
    }

    /// <summary>按地址查 AD（地址会随 DHCP 变，条目里记的是最近一次看到的地址）。</summary>
    public string? DigestForAddress(string? address)
    {
        address = Normalize(address);
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        lock (_gate)
        {
            return _entries.TryGetValue("addr:" + address, out var byAddr)
                ? byAddr.Digest
                : _entries.Values.FirstOrDefault(
                    e => string.Equals(e.Address, address, StringComparison.OrdinalIgnoreCase))?.Digest;
        }
    }

    /// <summary>
    /// 地址规范化：同一个对端时而写 <c>192.168.1.10</c>、时而写 <c>::ffff:192.168.1.10</c>
    /// （双栈 socket 的映射地址），不统一就查不到同一条。
    /// </summary>
    private static string? Normalize(string? address)
        => address is not null && address.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)
            ? address[7..]
            : address;

    /// <summary>清掉学到的值（换账号排查、或数据错了时用）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (_entries.Count == 0 && Current is null)
            {
                return;
            }

            _entries.Clear();
            Current = null;
            CurrentDeviceId = null;
            try
            {
                if (File.Exists(FilePath))
                {
                    File.Delete(FilePath);
                }
            }
            catch (Exception ex)
            {
                _log.Warn("Discovery", $"删除 {FilePath} 失败：{ex.Message}");
            }
        }
    }

    /// <summary>AD 是 6 个十六进制字符（大小写都见过，原样保留）。</summary>
    public static bool LooksValid(string? digest)
    {
        if (digest is null || digest.Length != 6)
        {
            return false;
        }

        foreach (var c in digest)
        {
            var isHex = (c >= '0' && c <= '9')
                        || (c >= 'a' && c <= 'f')
                        || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = document.RootElement;

            // 新格式：{ current, currentDeviceId, entries: [ {deviceId,digest,address,learnedAt} ] }
            if (root.TryGetProperty("entries", out var entriesElement)
                && entriesElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in entriesElement.EnumerateArray())
                {
                    var digest = ReadString(item, "digest");
                    if (!LooksValid(digest))
                    {
                        continue;
                    }

                    var deviceId = ReadString(item, "deviceId") ?? "addr:" + (ReadString(item, "address") ?? "?");
                    _entries[deviceId] = new Entry
                    {
                        DeviceId = deviceId,
                        Digest = digest!,
                        Address = ReadString(item, "address"),
                        LearnedAt = DateTimeOffset.TryParse(ReadString(item, "learnedAt"), out var at)
                            ? at
                            : DateTimeOffset.UtcNow,
                    };
                }

                Current = ReadString(root, "current");
                CurrentDeviceId = ReadString(root, "currentDeviceId");
                if (!LooksValid(Current))
                {
                    Current = _entries.Values.FirstOrDefault()?.Digest;
                    CurrentDeviceId = _entries.Keys.FirstOrDefault();
                }

                _log.Debug("Discovery",
                    $"读到 {_entries.Count} 条已学到的同账号摘要（全局 {Current ?? "空"}，"
                    + $"主设备 {CurrentDeviceId ?? "?"}）—— 换过账号的条目已各自独立保存");
                return;
            }

            // 旧格式（单槽）：{ digest, sourceDeviceId, learnedAt } —— 读进来当一条，下次保存自动升级
            var legacy = ReadString(root, "digest");
            if (!LooksValid(legacy))
            {
                if (legacy is not null)
                {
                    _log.Warn("Discovery", $"缓存的 AD 格式不对（{legacy}），忽略");
                }

                return;
            }

            var legacyDevice = ReadString(root, "sourceDeviceId") ?? "legacy";
            _entries[legacyDevice] = new Entry
            {
                DeviceId = legacyDevice,
                Digest = legacy!,
                Address = null,
                LearnedAt = DateTimeOffset.TryParse(ReadString(root, "learnedAt"), out var legacyAt)
                    ? legacyAt
                    : DateTimeOffset.UtcNow,
            };
            Current = legacy;
            CurrentDeviceId = legacyDevice;

            _log.Debug("Discovery", $"读到上次学到的同账号摘要 AD={legacy}（来源 {legacyDevice}，旧格式单条）");
        }
        catch (Exception ex)
        {
            _log.Warn("Discovery", $"读 {FilePath} 失败（当作没学到过）：{ex.Message}");
        }
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private void Save()
    {
        if (_entries.Count == 0 && Current is null)
        {
            return;
        }

        try
        {
            var builder = new System.Text.StringBuilder();
            builder.Append("{\n");
            builder.Append($"  \"current\": {JsonSerializer.Serialize(Current)},\n");
            builder.Append($"  \"currentDeviceId\": {JsonSerializer.Serialize(CurrentDeviceId)},\n");
            builder.Append("  \"entries\": [\n");

            var index = 0;
            foreach (var entry in _entries.Values.OrderBy(e => e.LearnedAt))
            {
                builder.Append("    {")
                    .Append($"\"deviceId\": {JsonSerializer.Serialize(entry.DeviceId)}, ")
                    .Append($"\"digest\": {JsonSerializer.Serialize(entry.Digest)}, ")
                    .Append($"\"address\": {JsonSerializer.Serialize(entry.Address)}, ")
                    .Append($"\"learnedAt\": {JsonSerializer.Serialize(entry.LearnedAt.ToString("O"))}")
                    .Append('}');
                if (++index < _entries.Count)
                {
                    builder.Append(',');
                }

                builder.Append('\n');
            }

            builder.Append("  ]\n}\n");
            AtomicFile.WriteAllText(FilePath, builder.ToString());
        }
        catch (Exception ex)
        {
            _log.Warn("Discovery", $"保存 AD 失败（本次运行仍生效）：{ex.Message}");
        }
    }
}
