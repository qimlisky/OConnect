namespace OConnect.Core.Models;

/// <summary>对端目录里的一项。</summary>
public sealed class RemoteEntry
{
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// 手机自己报的名字（<c>name</c> 字段，可能不带扩展名）。
    /// 官方 <c>downloadRequest</c> 的 <c>name</c> 用它，落盘文件名用 <see cref="Name"/>。
    /// </summary>
    public string RawName { get; set; } = string.Empty;

    /// <summary>相对共享目录根的路径（用 '/' 分隔）。</summary>
    public string RelativePath { get; set; } = string.Empty;

    public bool IsDirectory { get; set; }

    /// <summary>手机下发的类型串（<c>fileFormat</c>，如 <c>jpg</c> / <c>image/jpeg</c> / <c>mp4</c>，目录为空）。</summary>
    public string FileFormat { get; set; } = string.Empty;

    /// <summary>给图标解析用的键：优先用手机给的 <see cref="FileFormat"/>，没有才退回文件名。</summary>
    public string IconKey
    {
        get
        {
            // 相册桶按目录处理（用户明确：红色框里那些是文件夹），不再给它套图片图标；
            // 真正的图片图标留给相册里面的照片条目。
            if (IsBucket)
            {
                return Name;
            }

            if (string.IsNullOrEmpty(FileFormat))
            {
                return Name;
            }

            // "image/jpeg" → "image.jpeg"，末尾一段就是扩展名
            return "x." + FileFormat.Replace('/', '.').TrimStart('.');
        }
    }

    /// <summary>相册/分类桶（<c>file.category.query</c> 的 <c>bucketName</c> 项），双击进目录。</summary>
    public bool IsBucket { get; set; }

    /// <summary>桶里的条目数（仅 <see cref="IsBucket"/> 有值）。</summary>
    public int Count { get; set; }

    /// <summary>相册桶的封面路径（官方 <c>coverPath</c>）。</summary>
    public string CoverPath { get; set; } = string.Empty;

    /// <summary>相册桶的 <c>bucketKey</c>（官方 <c>album.set</c> 请求要带，如 <c>DCIM/Camera/</c>）。</summary>
    public string BucketKey { get; set; } = string.Empty;

    public long Size { get; set; }

    /// <summary>
    /// 手机侧的 <c>fileId</c>（官方 <c>/download?taskId=&amp;fileId=</c> 要这个）。
    ///
    /// <para><c>file.category.query</c> / <c>album.set</c> 的条目自带（真机原文 <c>"fileId":1000006454</c>）；
    /// <c>file.path.list</c> 的条目没有，得再问 <c>FileApiClient.TransferListAsync</c>。</para>
    /// </summary>
    public string FileId { get; set; } = string.Empty;

    /// <summary>回收站条目的 <c>recycleId</c>（普通条目为空）；回收站里彻底删除必须带它。</summary>
    public string RecycleId { get; set; } = string.Empty;

    public DateTimeOffset Modified { get; set; }

    public string SizeText => IsBucket
        ? (Count >= 0 ? Count + " 项" : string.Empty)
        : (IsDirectory ? string.Empty : TransferTask.FormatSize(Size));

    /// <summary>
    /// 「类型」列显示文本：文件夹/相册给中文名，文件给大写扩展名。
    /// 优先用手机下发的 <see cref="FileFormat"/>（<c>jpg</c> 或 <c>image/jpeg</c> 都认），
    /// 没有才退回文件名后缀；都没有就叫「文件」。
    /// </summary>
    public string TypeText
    {
        get
        {
            if (IsBucket)
            {
                return "相册";
            }

            if (IsDirectory)
            {
                return "文件夹";
            }

            var fmt = FileFormat;
            if (!string.IsNullOrEmpty(fmt))
            {
                var slash = fmt.LastIndexOf('/');
                if (slash >= 0)
                {
                    fmt = fmt[(slash + 1)..];
                }

                var dot = fmt.LastIndexOf('.');
                if (dot >= 0)
                {
                    fmt = fmt[(dot + 1)..];
                }
            }
            else
            {
                var dot = Name.LastIndexOf('.');
                fmt = dot >= 0 && dot < Name.Length - 1 ? Name[(dot + 1)..] : string.Empty;
            }

            return fmt.Length == 0 ? "文件" : fmt.ToUpperInvariant();
        }
    }

    public string ModifiedText => Modified.LocalDateTime.ToString("yyyy-MM-dd HH:mm");

    /// <summary>这一行是否显示「类型图标」（只有普通文件）。</summary>
    public bool ShowTypeIcon => !IsDirectory && !IsBucket;

    /// <summary>这一行是否显示「文件夹字形」（普通目录 + 相册桶）。</summary>
    public bool ShowFolderGlyph => IsDirectory || IsBucket;

    public string Glyph => (IsDirectory || IsBucket) ? "\uE8B7" : "\uE8A5";
}

/// <summary>
/// 官方文件页「一级菜单」的一项（来自 <c>file.root</c> 的 <c>result.data</c> 数组）。
///
/// <para>字段对应官方渲染层：<c>index</c> 就是二级页的 <c>pageName</c>（<c>"sn"</c> = 目录浏览，
/// 数字 = <c>file.category.query</c> 的 <c>categoryId</c>）；<c>id == 1001</c> 是回收站。</para>
/// </summary>
public sealed class RemoteMenuEntry
{
    /// <summary>菜单项 id，官方用 1001 判回收站。</summary>
    public int Id { get; set; }

    /// <summary>二级页 pageName：<c>"sn"</c> 或数字字符串（1/2/3/4/32/2048/1001…）。</summary>
    public string Index { get; set; } = string.Empty;

    /// <summary>菜单显示名（手机下发，中文由手机决定，前端不写死）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><c>sn</c> 项的目标目录，如 <c>/storage/emulated/0</c>。</summary>
    public string FilePath { get; set; } = string.Empty;

    public string BucketKey { get; set; } = string.Empty;

    /// <summary>按 App 分类（id=512）时手机下发 <c>pkgName</c>，请求要原样带上。</summary>
    public string PkgName { get; set; } = string.Empty;

    /// <summary>手机算好的条目数（<c>-1</c> 表示不限/未知）。</summary>
    public int Count { get; set; }

    /// <summary>右侧显示的数量文案。</summary>
    public string CountText => Count < 0 ? string.Empty : Count + " 项";

    public bool IsRecycleBin => Id == 1001 || Index == "1001";

    /// <summary>是否「目录浏览」页（官方 <c>pageName === "sn"</c>）。</summary>
    public bool IsPathBrowse => Index == "sn";

    /// <summary>数字型 categoryId；<c>sn</c> 或解析失败时为 -1。</summary>
    public int CategoryId => int.TryParse(Index, out var v) ? v : -1;

    public string Glyph => IsRecycleBin ? "\uE74D" : (IsPathBrowse ? "\uE8B7" : "\uE8F4");
}

/// <summary>对端 /api/info 的响应。</summary>
public sealed class RemoteInfo
{
    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = "1.0";

    public string Model { get; set; } = string.Empty;

    public string OsVersion { get; set; } = string.Empty;

    public string Manufacturer { get; set; } = string.Empty;

    public int Port { get; set; }

    public string DeviceId { get; set; } = string.Empty;

    public bool Success { get; set; }
}
