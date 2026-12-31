// ─── OHelper/ OHelper.Core / 受信任设备库 ─────────────────────────
//
// 【解决什么问题】
//   手机只要连上 7236 并完成 ODMF 握手，就会开始推画面，我们这边**立刻开窗**。
//   协议层没有任何「这台设备我信不信」的概念（见 docs/分析-设备身份与唯一性-2026-11-02.md）：
//     · 发现层过滤器（pp/*.java）只比 AD / 设备名 / 设备类型 / 开关，不查配对；
//     · 10152 的 accept 只看 keyType / linkType，`paired` `bonded` 零命中；
//     · ODMF 的 ECDH 只证明「这条 TCP 的对端握有本次私钥」，没有证书、没有长期身份。
//   所以「别让陌生手机往我屏幕上投东西」只能由我们**自己记名单**，这一层是纯本地的策略，
//   不是协议能力，也不假装是安全验证。
//
// 【信任键 key 怎么取】
//   优先用手机自报的 deviceId（PDID，12 位 hex，来自 SDP 的 `DeviceId` / SCP 的 sync），
//   拿不到时退化成 `ip:<地址>`。后者的弱点必须知道：DHCP 换了、或者别人占了同一个 IP，
//   就会被当成同一个 key —— 所以只做**兜底**，且日志里会明确写「按 IP 记的」。
//
// 【两种状态】
//   · 只用 NoteSeen() 记过的条目 = 见过但**未信任**（TrustedAt 仍是 null）；
//   · Trust() 之后 TrustedAt 有值 = 已信任，这类设备的投屏直接开窗，不再询问。
//   信任状态**只由用户显式动作改变**（确认对话框里勾了「信任此设备」，或以后从设备列表点信任）。
//
// 【为什么每次变更都立刻落盘】
//   信任决定必须跨重启存活：否则「关掉程序再开」就等于把陌生设备重新放进来一次。
//   文件很小（一台设备一条 ~200B），不值得做防抖。
//
// 【落盘加密】
//   trusted_devices.json 使用 DPAPI（CurrentUser，带附加熵）加密，文件头为
//   OHelper.Trusted.DPAPI.v1: + base64；旧版明文 JSON 在首次加载时自动迁移重写为密文。
// ──────────────────────────────────────────────────────────────────────────────

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OHelper.Core.Infrastructure;

namespace OHelper.Core.Devices;

/// <summary>
/// 受信任设备名单（<c>config/trusted_devices.json</c>）。
///
/// <para>**这是策略，不是验证**：它只决定「我们要不要自动给这台设备开投屏窗口」，
/// 不参与 10152/7236 的准入判定（协议层本来也没有这个能力）。</para>
/// </summary>
public sealed class TrustedDeviceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>拿不到 deviceId 时用来当 key 的前缀。</summary>
    public const string AddressKeyPrefix = "ip:";

    /// <summary>密文文件头；新版文件一律以它开头，后面跟 DPAPI 密文的 base64。</summary>
    private const string ProtectedPrefix = "OHelper.Trusted.DPAPI.v1:";

    /// <summary>DPAPI 附加熵（防止同用户下别的程序拿同一密文直接解密）。</summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("OHelper.trusted-devices.v1");

    private readonly object _gate = new();
    private readonly LogService _log;
    private readonly List<Entry> _entries = new();

    public TrustedDeviceStore(LogService log)
    {
        _log = log;
        Load();
    }

    /// <summary>一条设备记录。</summary>
    public sealed class Entry
    {
        /// <summary>信任键：deviceId（12 位 hex）或 <c>ip:1.2.3.4</c>。</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>纯 deviceId（拿不到时为空，此时 Key 是 ip: 形式）。</summary>
        public string DeviceId { get; set; } = string.Empty;

        /// <summary>最后一次见到的显示名（手机自己报的名字，或设备库里的别名）。</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>最后一次见到的地址。</summary>
        public string Address { get; set; } = string.Empty;

        /// <summary>TOFU 设备码（如 <c>K7F-2Q9</c>）：纯识别用，不参与准入判定。</summary>
        public string Token { get; set; } = string.Empty;

        public DateTimeOffset FirstSeen { get; set; }

        public DateTimeOffset LastSeen { get; set; }

        /// <summary>用户什么时候点了「信任」。null = 见过但未信任。</summary>
        public DateTimeOffset? TrustedAt { get; set; }

        /// <summary>成功开过几次投屏窗口（诊断用，不影响判定）。</summary>
        public int CastCount { get; set; }

        /// <summary>是否已信任（TrustedAt 有值）。计算属性，不写进 JSON。</summary>
        [JsonIgnore]
        public bool IsTrusted => TrustedAt is not null;
    }

    private static string FilePath => Path.Combine(AppPaths.ConfigDirectory, "trusted_devices.json");

    /// <summary>全部条目（按最后见到时间倒序，UI 可直接绑）。</summary>
    public IReadOnlyList<Entry> All
    {
        get
        {
            lock (_gate)
            {
                return _entries
                    .OrderByDescending(e => e.LastSeen)
                    .Select(Clone)
                    .ToList();
            }
        }
    }

    /// <summary>
    /// 由 deviceId / 地址组成信任键。两个都拿不到时返回 <c>null</c>
    /// （调用方必须把「认不出是谁」当成未信任处理）。
    /// </summary>
    public static string? BuildKey(string? deviceId, string? address)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            return deviceId.Trim().ToUpperInvariant();
        }

        return string.IsNullOrWhiteSpace(address)
            ? null
            : AddressKeyPrefix + address.Trim();
    }

    /// <summary>是否已信任。key 为空 = 未信任（宁可多问一次，也不要默认放行）。</summary>
    public bool IsTrusted(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (_gate)
        {
            var entry = Find(key);
            return entry?.IsTrusted == true;
        }
    }

    /// <summary>取一条（拷贝）。</summary>
    public Entry? Get(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        lock (_gate)
        {
            var entry = Find(key);
            return entry is null ? null : Clone(entry);
        }
    }

    /// <summary>
    /// 记「见过这台设备」——**不改变信任状态**（新建的条目 TrustedAt 仍是 null）。
    /// 每次投屏请求都调用它，这样「见过但没信任」的设备也能在 UI 里列出来。
    /// </summary>
    public Entry NoteSeen(string key, string? deviceId, string? name, string? address, string? token = null)
    {
        lock (_gate)
        {
            var entry = Find(key);
            var now = DateTimeOffset.Now;

            if (entry is null)
            {
                entry = new Entry
                {
                    Key = key,
                    DeviceId = deviceId?.Trim().ToUpperInvariant() ?? string.Empty,
                    FirstSeen = now,
                };
                _entries.Add(entry);
            }

            if (!string.IsNullOrWhiteSpace(name))
            {
                entry.Name = name.Trim();
            }

            if (!string.IsNullOrWhiteSpace(address))
            {
                entry.Address = address.Trim();
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                entry.Token = token.Trim();
            }

            entry.LastSeen = now;
            var snapshot = Clone(entry);
            SaveLocked();
            return snapshot;
        }
    }

    /// <summary>标记为已信任（用户显式动作）。<paramref name="token"/> 是 TOFU 设备码，仅用于识别与显示。</summary>
    public Entry Trust(string key, string? deviceId, string? name, string? address, string? token = null)
    {
        bool isNewTrust;
        Entry snapshot;

        lock (_gate)
        {
            var entry = Find(key);
            var now = DateTimeOffset.Now;

            if (entry is null)
            {
                entry = new Entry
                {
                    Key = key,
                    DeviceId = deviceId?.Trim().ToUpperInvariant() ?? string.Empty,
                    FirstSeen = now,
                    LastSeen = now,
                };
                _entries.Add(entry);
            }

            isNewTrust = entry.TrustedAt is null;
            entry.TrustedAt = now;

            if (!string.IsNullOrWhiteSpace(name))
            {
                entry.Name = name.Trim();
            }

            if (!string.IsNullOrWhiteSpace(address))
            {
                entry.Address = address.Trim();
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                entry.Token = token.Trim();
            }

            snapshot = Clone(entry);
            SaveLocked();
        }

        if (isNewTrust)
        {
            _log.Debug("Trust", $"已信任设备 {Describe(snapshot)}");
        }

        return snapshot;
    }

    /// <summary>
    /// PDID 是主身份，地址只是随连接更新的属性：已认证连上同一台设备后，
    /// 把已有条目的 Address 更新为新地址（保留信任状态、显示名和计数）。
    /// 没有对应条目时不新建，返回 false。
    /// </summary>
    public bool UpdateAddress(string? deviceId, string? address)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var key = BuildKey(deviceId, address);
        if (key is null)
        {
            return false;
        }

        lock (_gate)
        {
            var entry = Find(key);
            if (entry is null)
            {
                return false;
            }

            var newAddress = address.Trim();
            if (PeerAddress.Same(entry.Address, newAddress))
            {
                return false;
            }

            entry.Address = newAddress;
            entry.LastSeen = DateTimeOffset.Now;
            SaveLocked();
            _log.Info("Trust", $"信任条目 {Describe(Clone(entry))} 的地址更新为 {newAddress}");
            return true;
        }
    }

    /// <summary>取消信任（设备仍留在名单里，只是下次投屏要重新确认）。</summary>
    public bool Untrust(string key)
    {
        Entry? snapshot;

        lock (_gate)
        {
            var entry = Find(key);
            if (entry?.TrustedAt is null)
            {
                return false;
            }

            entry.TrustedAt = null;
            snapshot = Clone(entry);
            SaveLocked();
        }

        _log.Info("Trust", $"已取消信任设备 {Describe(snapshot)} —— 下次投屏会重新询问");

        return true;
    }

    /// <summary>从信任名单中彻底删除一条记录（“忘记设备”用，之后不会再自动连接）。</summary>
    public bool Remove(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        Entry? snapshot;
        lock (_gate)
        {
            var index = _entries.FindIndex(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return false;
            }

            snapshot = Clone(_entries[index]);
            _entries.RemoveAt(index);
            SaveLocked();
        }

        _log.Debug("Trust", $"已从信任名单移除设备 {Describe(snapshot)}");
        return true;
    }

    /// <summary>开窗成功后累加计数（诊断用）。</summary>
    public void NoteCastStarted(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_gate)
        {
            var entry = Find(key);
            if (entry is null)
            {
                return;
            }

            entry.CastCount++;
            entry.LastSeen = DateTimeOffset.Now;
            SaveLocked();
        }
    }

    private Entry? Find(string key)
        => _entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));

    private static Entry Clone(Entry entry) => new()
    {
        Key = entry.Key,
        DeviceId = entry.DeviceId,
        Name = entry.Name,
        Address = entry.Address,
        Token = entry.Token,
        FirstSeen = entry.FirstSeen,
        LastSeen = entry.LastSeen,
        TrustedAt = entry.TrustedAt,
        CastCount = entry.CastCount,
    };

    private static string Describe(Entry? entry)
    {
        if (entry is null)
        {
            return "(未知)";
        }

        var name = string.IsNullOrWhiteSpace(entry.Name) ? "未命名设备" : entry.Name;
        var address = string.IsNullOrWhiteSpace(entry.Address) ? "地址未知" : entry.Address;
        return $"{name} @ {address}（key={entry.Key}）";
    }

    // ── 落盘 ──────────────────────────────────────────────────────────────────

    private void Load()
    {
        var path = FilePath;
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var raw = File.ReadAllText(path).Trim();
            var migratedFromPlaintext = false;
            string json;

            if (raw.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            {
                var blob = Convert.FromBase64String(raw[ProtectedPrefix.Length..]);
                var plain = ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser);
                json = Encoding.UTF8.GetString(plain);
            }
            else
            {
                // 旧版明文 JSON：照读，读完立刻重写为 DPAPI 密文（迁移）。
                json = raw;
                migratedFromPlaintext = raw.StartsWith("[", StringComparison.Ordinal);
            }

            var list = JsonSerializer.Deserialize<List<Entry>>(json, JsonOptions);
            if (list is null)
            {
                return;
            }

            foreach (var entry in list)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(entry.DeviceId) && !entry.Key.StartsWith(AddressKeyPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    entry.DeviceId = entry.Key;
                }

                _entries.Add(entry);
            }

            var trusted = _entries.Count(e => e.IsTrusted);
            if (_entries.Count > 0)
            {
                _log.Debug("Trust", $"已加载受信任设备名单：{_entries.Count} 台见过 / {trusted} 台已信任");
            }

            if (migratedFromPlaintext)
            {
                lock (_gate)
                {
                    SaveLocked();
                }
            }
        }
        catch (Exception ex)
        {
            // 读坏了就当空名单（所有人都是陌生设备）—— 这比「读坏了就等于全放行」安全
            _log.Exception("Trust", ex, "读取受信任设备名单失败，按空名单处理（陌生设备一律询问）");
            _entries.Clear();
        }
    }

    /// <summary>**调用方必须已持锁**。</summary>
    private void SaveLocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(_entries, JsonOptions);
            var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser);
            AtomicFile.WriteAllText(FilePath, ProtectedPrefix + Convert.ToBase64String(blob));
        }
        catch (Exception ex)
        {
            _log.Exception("Trust", ex, "保存受信任设备名单失败（本次运行内仍然生效）");
        }
    }
}
