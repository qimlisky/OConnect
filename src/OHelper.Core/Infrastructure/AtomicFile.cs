namespace OHelper.Core.Infrastructure;

/// <summary>
/// 原子写文本：先写同目录的 <c>.tmp</c>，再 <c>File.Move(overwrite)</c> 顶替。
/// 断电/崩溃时目标文件要么是旧的完整内容、要么是新的完整内容，不会留下半个 JSON。
/// </summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string contents)
        => WriteBytesCore(path, new System.Text.UTF8Encoding(false).GetBytes(contents));

    public static void WriteAllBytes(string path, byte[] contents)
        => WriteBytesCore(path, contents);

    private static void WriteBytesCore(string path, byte[] contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tmp = path + ".tmp";

        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(contents, 0, contents.Length);
            stream.Flush(flushToDisk: true);
        }

        File.Move(tmp, path, overwrite: true);
    }
}
