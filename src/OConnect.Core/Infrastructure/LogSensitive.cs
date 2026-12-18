using System;
using System.Text.RegularExpressions;

namespace OConnect.Core.Infrastructure;

/// <summary>
/// 敏感日志开关与脱敏工具。
///
/// <para><b>开关只在代码里</b>：<see cref="Enabled"/> 是常量，当前为 <c>false</c>（正式发布状态，日志不出现
/// 密钥、公钥、剪贴板正文、通知正文、设备码、账号摘要、IP、本机路径）。本机排障需要看原始值时，
/// 只能手动把代码里这个常量改成 <c>true</c> 再重新编译；配置文件、设置页、环境变量、Debug/Release
/// 配置切换都改不了它。</para>
///
/// <para>兜底：<see cref="LogService"/>、<see cref="HealthLog"/>、<see cref="Breadcrumbs"/> 写出的每条文本
/// 都会过一遍 <see cref="Sanitize"/>，自动把 IPv4、长十六进制串（KSC/alias/PDID/账号摘要/密文）、
/// 分隔十六进制字节串/MAC、Windows 本机路径替换成占位符；不能靠模式识别的（剪贴板正文、通知正文、base64 公钥、明文报文）
/// 在调用点用 <see cref="Text"/> / <see cref="Base64"/> / <see cref="Hex(byte[])"/> 显式遮住。</para>
/// </summary>
public static class LogSensitive
{
    /// <summary>false = 日志脱敏（当前正式状态）；true = 日志输出完整敏感信息，仅限本机调试时手动改。</summary>
    public const bool Enabled = false;

    public const string Mask = "<已脱敏>";

    private static readonly Regex Ipv4 = new(@"(?<![\d.])\d{1,3}(\.\d{1,3}){3}(?![\d.])", RegexOptions.Compiled);
    private static readonly Regex HexToken = new(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{6,}(?![0-9A-Fa-f])", RegexOptions.Compiled);
    // MAC / 空格、冒号、短横分隔的十六进制字节串（HexPreview、蓝牙地址等，单段只有 2 位，HexToken 抓不到）。
    private static readonly Regex SeparatedHex = new(
        @"(?<![0-9A-Fa-f])(?:[0-9A-Fa-f]{2}(?::|-|\s)){5,}[0-9A-Fa-f]{2}(?![0-9A-Fa-f])",
        RegexOptions.Compiled);
    private static readonly Regex WinPath = new(@"[A-Za-z]:\\[^\s""'<>|]+", RegexOptions.Compiled);

    /// <summary>十六进制字节：Debug 原样输出，Release 返回占位符。</summary>
    public static string Hex(byte[]? data)
        => Enabled ? (data is null ? "(null)" : Convert.ToHexString(data)) : Mask;

    /// <summary>已经是十六进制文本的敏感串。</summary>
    public static string Hex(string? hex) => Enabled ? (hex ?? string.Empty) : Mask;

    /// <summary>敏感文本（剪贴板正文、报文原文等）：Release 只保留长度。</summary>
    public static string Text(string? text)
        => Enabled ? (text ?? string.Empty) : $"{Mask}({text?.Length ?? 0} 字)";

    /// <summary>base64 敏感串（公钥、iv 等）。</summary>
    public static string Base64(string? b64) => Enabled ? (b64 ?? string.Empty) : Mask;

    /// <summary>Release 下对整条日志做模式脱敏（IP / 长 hex / 本机路径）；Debug 原样返回。</summary>
    public static string Sanitize(string message)
    {
        if (Enabled || string.IsNullOrEmpty(message))
        {
            return message;
        }

        var s = WinPath.Replace(message, "<路径>");
        s = Ipv4.Replace(s, "<IP>");
        s = SeparatedHex.Replace(s, "<HEX>");
        s = HexToken.Replace(s, "<HEX>");
        return s;
    }
}