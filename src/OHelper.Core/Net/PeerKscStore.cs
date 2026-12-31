using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OHelper.Core.Infrastructure;

namespace OHelper.Core.Net;

/// <summary>
/// 按对端 <c>deviceId</c> 持久化 SCP 的 KSC（16B）与 kscAlias（6B）。
///
/// 为什么必须持久化：手机 AF 层做认证时会拿**它缓存的、上一轮的** alias 来发请求
/// （实测 13:15:47 那轮请求里的 alias 是 13:15:31 我们发的）。如果每轮随机生成，
/// 我们按本轮 KSC 去验旧 alias 的 MAC 必然失败，手机侧也会报
/// <c>SessionKscNotMatch</c> / <c>SessionKscAliasNotMatch</c>。
///
/// 落盘位置：<c>%LOCALAPPDATA%\OHelper\config\peer-ksc.json</c>（不可写时退回 exe\data\config）。
/// 文件内容为 DPAPI 密文（<c>OHelper.KSC.DPAPI.v1:</c> + base64），密钥绑定当前 Windows 用户；
/// 旧版明文 JSON 文件在首次加载时自动读出并重写为密文。
/// </summary>
public sealed class PeerKscStore
{
    /// <summary>密文文件头；新版文件一律以它开头，后面跟 DPAPI 密文的 base64。</summary>
    private const string ProtectedPrefix = "OHelper.KSC.DPAPI.v1:";

    /// <summary>DPAPI 附加熵（防止同用户下别的程序拿同一密文直接 CryptUnprotectData 解出）。</summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("OHelper.peer-ksc.v1");

    private readonly object _gate = new();
    private readonly string _path;
    private readonly Dictionary<string, PeerKsc> _peers = new(StringComparer.OrdinalIgnoreCase);

    public PeerKscStore(string? path = null)
    {
        _path = path ?? Path.Combine(AppPaths.ConfigDirectory, "peer-ksc.json");
        Load();
    }

    public string FilePath => _path;

    /// <summary>一条对端 KSC 记录。</summary>
    public sealed class PeerKsc
    {
        [JsonPropertyName("deviceId")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("ksc")]
        public string Ksc { get; set; } = string.Empty;

        [JsonPropertyName("alias")]
        public string Alias { get; set; } = string.Empty;

        [JsonPropertyName("createdAt")]
        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>
        /// 手机**回过 accept**（=真正接受了配对）的时刻；null = 只交换过 SyncSecure、还没得到确认。
        ///
        /// <para>「这次是首次配对还是要免授权重连」就靠它区分：KSC 只要跑一次 SyncSecure 就会被建出来，
        /// 拿它当「已配对」会把首次也算进去；只有 accept 才是手机那边的确认。</para>
        /// </summary>
        [JsonPropertyName("confirmedAt")]
        public DateTimeOffset? ConfirmedAt { get; set; }
    }

    /// <summary>取该对端的稳定 KSC；没有就生成一条并落盘。</summary>
    public PeerKsc GetOrCreate(string deviceId)
    {
        var key = Normalize(deviceId);

        lock (_gate)
        {
            if (_peers.TryGetValue(key, out var existing) && IsUsable(existing))
            {
                return existing;
            }

            var entry = new PeerKsc
            {
                DeviceId = key,
                Ksc = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)),
                Alias = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)),
                CreatedAt = DateTimeOffset.Now,
            };

            _peers[key] = entry;
            Save();
            return entry;
        }
    }

    /// <summary>
    /// 该对端是否**已确认配对**（手机回过 accept）。决定重连时发
    /// <c>"interact hello"</c> 还是 <c>"reconnect interact hello"</c>。
    ///
    /// <para>必须在 <see cref="GetOrCreate"/> 之前调用 —— 后者没有记录时会立刻建一条（未确认）。</para>
    /// </summary>
    public bool IsConfirmed(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        lock (_gate)
        {
            return _peers.TryGetValue(Normalize(deviceId), out var entry)
                   && IsUsable(entry)
                   && entry.ConfirmedAt is not null;
        }
    }

    /// <summary>删除该对端的 KSC 记录（“忘记设备”时清理，下次配对重新生成）。</summary>
    public bool Remove(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_peers.Remove(Normalize(deviceId)))
            {
                return false;
            }

            Save();
            return true;
        }
    }

    /// <summary>记「手机接受过这台 PC」—— 之后重连走 reconnect 文本、不再要授权。</summary>
    public void MarkConfirmed(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        lock (_gate)
        {
            var key = Normalize(deviceId);
            if (!_peers.TryGetValue(key, out var entry) || !IsUsable(entry))
            {
                return;
            }

            entry.ConfirmedAt = DateTimeOffset.Now;
            Save();
        }
    }

    /// <summary>
    /// 按 <c>(deviceId, alias)</c> 找 KSC。
    /// 顺序：① 同 deviceId；② 同 alias 的任意 device（对齐手机端 <c>("", alias)</c> 兜底）。
    /// 同 deviceId 但 alias 不同时仍返回该 device 的 KSC（<paramref name="aliasMatched"/> = false），
    /// 由调用方决定是否回 <c>AUTH_KSC_ERROR</c>。
    /// </summary>
    public bool TryResolve(string deviceId, ReadOnlySpan<byte> alias, out byte[] ksc, out bool aliasMatched)
    {
        ksc = Array.Empty<byte>();
        aliasMatched = false;

        lock (_gate)
        {
            if (_peers.TryGetValue(Normalize(deviceId), out var entry) && IsUsable(entry))
            {
                return Resolve(entry, alias, out ksc, out aliasMatched);
            }

            foreach (var candidate in _peers.Values)
            {
                if (IsUsable(candidate) && AliasEquals(candidate, alias))
                {
                    return Resolve(candidate, alias, out ksc, out aliasMatched);
                }
            }

            return false;
        }
    }

    private static bool Resolve(PeerKsc entry, ReadOnlySpan<byte> alias, out byte[] ksc, out bool aliasMatched)
    {
        ksc = Array.Empty<byte>();
        aliasMatched = false;

        try
        {
            ksc = Convert.FromHexString(entry.Ksc);
            aliasMatched = AliasEquals(entry, alias);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool AliasEquals(PeerKsc entry, ReadOnlySpan<byte> alias)
    {
        try
        {
            var stored = Convert.FromHexString(entry.Alias);
            return alias.Length == stored.Length && alias.SequenceEqual(stored);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsUsable(PeerKsc entry) => entry.Ksc.Length == 32 && entry.Alias.Length == 12;

    private static string Normalize(string deviceId)
    {
        var value = deviceId.Trim();
        if (value.StartsWith("scp-", StringComparison.OrdinalIgnoreCase))
        {
            value = value[4..];
        }

        return value.ToUpperInvariant();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var raw = File.ReadAllText(_path).Trim();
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

            var list = JsonSerializer.Deserialize<List<PeerKsc>>(json);
            if (list is null)
            {
                return;
            }

            foreach (var entry in list)
            {
                if (!string.IsNullOrWhiteSpace(entry.DeviceId) && IsUsable(entry))
                {
                    // 旧版本文件里没有 confirmedAt：这些记录都是当年真实跑通过的老对端，
                    // 直接按「已确认」处理 —— 否则升级后第一次重连还会被当首次、再弹一次授权。
                    entry.ConfirmedAt ??= entry.CreatedAt == default ? DateTimeOffset.Now : entry.CreatedAt;
                    var key = Normalize(entry.DeviceId);
                    // 归一化后同一台手机可能出现 scp-<hex> 和裸 <hex> 两条重复记录：保留较新的一条，
                    // 避免两条不同 KSC 交替下发给手机。
                    entry.DeviceId = key;
                    if (!_peers.TryGetValue(key, out var existing) || entry.CreatedAt >= existing.CreatedAt)
                    {
                        _peers[key] = entry;
                    }
                }
            }

            if (migratedFromPlaintext && _peers.Count > 0)
            {
                Save();
            }
        }
        catch
        {
            // 配置坏了/换用户后解不开不应影响启动：当作空库，下一次 GetOrCreate 会重建。
        }
    }

    private void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(_peers.Values.ToList(), new JsonSerializerOptions { WriteIndented = true });
            var blob = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser);
            AtomicFile.WriteAllText(_path, ProtectedPrefix + Convert.ToBase64String(blob));
        }
        catch
        {
            // 写不进去只影响「下次重连还得重新配对」，不阻塞当前连接。
        }
    }
}
