using System;

namespace OConnect.Core.Transfer;

/// <summary>
/// 手机文件删除路径的安全闸门：在任何 <c>file.operate operateType=5</c> 请求发出前，
/// 只允许删除手机共享存储根目录下的明确子路径。
/// 阻止空路径/根目录、路径穿越（<c>/../</c>）、反斜杠/控制字符，以及根目录下的 Android 系统数据目录。
/// </summary>
public static class PhoneFileDeleteGuard
{
    private const string ProtectedTopLevelFolder = "Android";

    /// <summary>校验并规范化待删除路径。返回 false 时不得发送任何删除请求。</summary>
    public static bool TryValidateDeletePath(string? fullPath, out string normalized, out string reason)
    {
        normalized = string.Empty;
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(fullPath))
        {
            reason = "删除路径为空，已阻止";
            return false;
        }

        var path = fullPath.Trim();
        if (path.Length > 4096)
        {
            reason = "删除路径过长，已阻止";
            return false;
        }

        for (var i = 0; i < path.Length; i++)
        {
            var c = path[i];
            if (c == '\0' || char.IsControl(c))
            {
                reason = "删除路径包含非法控制字符，已阻止";
                return false;
            }

            if (c == '\\')
            {
                reason = "删除路径包含非法分隔符，已阻止";
                return false;
            }
        }

        var root = FileApiClient.PhoneStorageRoot;
        var prefix = root + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            reason = "只允许删除手机共享存储内的文件";
            return false;
        }

        var trimmed = path.TrimEnd('/');
        if (trimmed.Length <= root.Length)
        {
            reason = "不能删除手机存储根目录";
            return false;
        }

        var relative = trimmed[prefix.Length..];
        if (relative.Length == 0)
        {
            reason = "不能删除手机存储根目录";
            return false;
        }

        var segments = relative.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                reason = "删除路径包含非法目录段，已阻止";
                return false;
            }
        }

        if (segments[0].Equals(ProtectedTopLevelFolder, StringComparison.OrdinalIgnoreCase))
        {
            reason = "手机存储里的 Android 系统数据目录受保护，不能删除";
            return false;
        }

        normalized = trimmed;
        return true;
    }

    /// <summary>取 Android 风格路径的父目录；根下直接一层返回根目录。</summary>
    public static string GetParentPath(string fullPath)
    {
        var trimmed = fullPath.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? string.Empty : trimmed[..slash];
    }
}