using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.Transfer;

/// <summary>
/// OShare 传输对端（手机）TLS 证书指纹固定表（TOFU：首次见面记录，之后不一致即拒绝）。
/// 手机端证书并非永久不变（系统升级、重装互联服务等会轮换），所以不一致时不能直接判死，
/// 也不能静默信任：由上层弹窗让用户确认后，再调用 <see cref="Trust"/> 更新该地址的指纹。
/// 指纹文件：<c>%LOCALAPPDATA%\OConnect\config\oshare-cert-pins.json</c>（不含任何密钥）。
/// </summary>
internal static class OShareCertPins
{
    public enum CheckResult
    {
        Match,
        FirstSeen,
        Mismatch,
        MissingCert,
    }

    private static readonly object Gate = new();
    private static Dictionary<string, string>? _pins;

    /// <summary>本进程最近一次校验到的证书不一致（host → 旧/新指纹），供调用方生成弹窗提示。</summary>
    private static readonly Dictionary<string, MismatchInfo> LastMismatches = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>用户本次运行中已明确拒绝的新证书（host → 实际指纹），同一证书不再重复弹窗骚扰。</summary>
    private static readonly Dictionary<string, string> Rejected = new(StringComparer.OrdinalIgnoreCase);

    private static string FilePath => Path.Combine(AppPaths.ConfigDirectory, "oshare-cert-pins.json");

    public static CheckResult Check(string host, X509Certificate? cert, out string actual, out string expected)
    {
        actual = string.Empty;
        expected = string.Empty;
        if (cert is null)
        {
            return CheckResult.MissingCert;
        }

        actual = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
        var key = host.Trim();
        lock (Gate)
        {
            _pins ??= Load();
            if (_pins.TryGetValue(key, out var pinned))
            {
                expected = pinned;
                if (string.Equals(pinned, actual, StringComparison.OrdinalIgnoreCase))
                {
                    LastMismatches.Remove(key);
                    Rejected.Remove(key);
                    return CheckResult.Match;
                }

                LastMismatches[key] = new MismatchInfo(pinned, actual);
                return CheckResult.Mismatch;
            }

            _pins[key] = actual;
            LastMismatches.Remove(key);
            Rejected.Remove(key);
            Save();
            return CheckResult.FirstSeen;
        }
    }

    /// <summary>取最近一次发现的证书变化（用于识别 TLS 拒绝就是证书不一致导致的）。</summary>
    public static bool TryGetLastMismatch(string host, out string expected, out string actual)
    {
        lock (Gate)
        {
            if (LastMismatches.TryGetValue(host.Trim(), out var info))
            {
                expected = info.Expected;
                actual = info.Actual;
                return true;
            }
        }

        expected = string.Empty;
        actual = string.Empty;
        return false;
    }

    /// <summary>用户本次运行中是否已经拒绝过这张新证书。</summary>
    public static bool WasRejected(string host, string actual)
    {
        lock (Gate)
        {
            return Rejected.TryGetValue(host.Trim(), out var rejected)
                && string.Equals(rejected, actual, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>用户拒绝信任新证书：只在内存里记下，重启程序后会再次询问。</summary>
    public static void Reject(string host, string actual)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(actual))
        {
            return;
        }

        lock (Gate)
        {
            Rejected[host.Trim()] = actual.Trim().ToUpperInvariant();
        }
    }

    /// <summary>用户明确确认信任新证书后，更新并持久化该地址的指纹。</summary>
    public static void Trust(string host, string actual)
    {
        var key = host.Trim();
        var fp = actual.Trim().ToUpperInvariant();
        if (key.Length == 0 || fp.Length != 64 || !fp.All(Uri.IsHexDigit))
        {
            return;
        }

        lock (Gate)
        {
            _pins ??= Load();
            _pins[key] = fp;
            LastMismatches.Remove(key);
            Rejected.Remove(key);
            Save();
        }
    }

    public static void Forget(string host)
    {
        lock (Gate)
        {
            _pins ??= Load();
            var key = host.Trim();
            var changed = _pins.Remove(key);
            LastMismatches.Remove(key);
            Rejected.Remove(key);
            if (changed)
            {
                Save();
            }
        }
    }

    private static Dictionary<string, string> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath))
                    ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // 读坏了就当没有固定记录，下一次连接重新记录
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static void Save()
    {
        try
        {
            AtomicFile.WriteAllText(
                FilePath,
                JsonSerializer.Serialize(_pins, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 写不进去只影响下次连接仍按首次处理
        }
    }

    private readonly record struct MismatchInfo(string Expected, string Actual);
}

/// <summary>供上层 UI 在弹窗里确认后更新/拒绝手机新证书指纹的入口。</summary>
public static class OShareCertificateTrust
{
    public static bool WasRejected(string host, string actual)
        => OShareCertPins.WasRejected(host, actual);

    public static void Reject(string host, string actual)
        => OShareCertPins.Reject(host, actual);

    public static void Trust(string host, string actual)
        => OShareCertPins.Trust(host, actual);
}

/// <summary>
/// 手机传输端口证书与本地固定指纹不一致。上层据此弹窗让用户确认是否信任新证书，
/// 而不是把问题埋在一句 "remote certificate was rejected" 里。
/// </summary>
public sealed class OShareCertificateChangedException : Exception
{
    public string Host { get; }

    public string ExpectedFingerprint { get; }

    public string ActualFingerprint { get; }

    public OShareCertificateChangedException(
        string host, string expectedFingerprint, string actualFingerprint, Exception? inner = null)
        : base($"手机传输证书已变化：{host} 旧指纹={expectedFingerprint} 新指纹={actualFingerprint}", inner)
    {
        Host = host;
        ExpectedFingerprint = expectedFingerprint;
        ActualFingerprint = actualFingerprint;
    }
}