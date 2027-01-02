namespace OHelper.Core.Updates;

/// <summary>GitHub Release 中的 <c>update.json</c>：指向当前版本完整包和按旧版本索引的增量包。</summary>
public sealed class UpdateIndex
{
    public string Version { get; set; } = string.Empty;

    public string? Tag { get; set; }

    public UpdateAssetInfo Full { get; set; } = new();

    public Dictionary<string, UpdateAssetInfo> Patches { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Release 里的一个更新包资产。</summary>
public sealed class UpdateAssetInfo
{
    public string File { get; set; } = string.Empty;

    public long Size { get; set; }

    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>增量包内的 <c>patch-manifest.json</c>。</summary>
public sealed class PatchManifest
{
    public string Version { get; set; } = string.Empty;

    public string FromVersion { get; set; } = string.Empty;

    public List<PatchFileInfo> Files { get; set; } = new();

    public List<string> Delete { get; set; } = new();
}

public sealed class PatchFileInfo
{
    public string Path { get; set; } = string.Empty;

    public long Size { get; set; }

    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>Release 资产里的 <c>manifest-vX.Y.Z.json</c>：某个版本完整包的文件清单。</summary>
public sealed class ReleaseManifest
{
    public string Version { get; set; } = string.Empty;

    public List<PatchFileInfo> Files { get; set; } = new();
}

/// <summary>一次更新检查的结果：当前版本、目标版本、选中了增量包还是完整包。</summary>
public sealed record UpdatePlan(
    string CurrentVersion,
    string Version,
    UpdateAssetInfo Asset,
    bool IsPatch,
    string DownloadUrl)
{
    /// <summary>完整包更新时要清理的旧文件（当前版本清单有、目标版本清单没有）。</summary>
    public List<string> FullDeletePaths { get; } = new();
}
