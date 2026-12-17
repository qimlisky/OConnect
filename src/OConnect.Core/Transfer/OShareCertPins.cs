using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using OConnect.Core.Infrastructure;

namespace OConnect.Core.Transfer;

/// <summary>
/// OShare 传输对端（手机）TLS 证书指纹固定表（TOFU：首次见面记录，之后不一致即拒绝）。
/// 手机端用的是固定自签证书（官方 SDK 内置 dotnetty.com.pfx），证书不随会话变化，
/// 所以按对端 IP 记住 SHA-256 指纹即可挡住同网段的中间人冒充。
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
                return string.Equals(pinned, actual, StringComparison.OrdinalIgnoreCase)
                    ? CheckResult.Match
                    : CheckResult.Mismatch;
            }

            _pins[key] = actual;
            Save();
            return CheckResult.FirstSeen;
        }
    }

    public static void Forget(string host)
    {
        lock (Gate)
        {
            _pins ??= Load();
            if (_pins.Remove(host.Trim()))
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
}