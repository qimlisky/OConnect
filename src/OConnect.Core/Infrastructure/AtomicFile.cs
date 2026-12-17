namespace OConnect.Core.Infrastructure;

/// <summary>
/// 原子写文本：先写同目录的 <c>.tmp</c>，再 <c>File.Move(overwrite)</c> 顶替。
/// 断电/崩溃时目标文件要么是旧的完整内容、要么是新的完整内容，不会留下半个 JSON。
/// </summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tmp = path + ".tmp";

        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
        {
            writer.Write(contents);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        File.Move(tmp, path, overwrite: true);
    }
}
