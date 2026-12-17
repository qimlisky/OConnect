using System.Collections.Concurrent;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace OConnect.Wpf.Views;

/// <summary>
/// 文件名 → WinUI 同款文件类型图标（Assets\FileIcons 里的官方 PNG）。
/// 对照 winui3APP\Converters\FileIconConverter.cs 的扩展名映射，避免 WPF 版
/// 继续用统一的 Segoe 文档字形冒充所有文件。
/// </summary>
public sealed class FileIconConverter : IValueConverter
{
    private const string DefaultIcon = "default_icon.png";

    private static readonly ConcurrentDictionary<string, BitmapImage?> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jpg"] = "jpg_icon.png", ["jpeg"] = "jpg_icon.png", ["png"] = "jpg_icon.png",
        ["gif"] = "jpg_icon.png", ["bmp"] = "jpg_icon.png", ["webp"] = "jpg_icon.png",
        ["heic"] = "jpg_icon.png", ["heif"] = "jpg_icon.png", ["jfif"] = "jpg_icon.png",

        ["avi"] = "avi_icon.png", ["mp4"] = "avi_icon.png", ["mkv"] = "avi_icon.png",
        ["mov"] = "avi_icon.png", ["3gp"] = "avi_icon.png", ["webm"] = "avi_icon.png",
        ["flv"] = "avi_icon.png", ["wmv"] = "avi_icon.png", ["ts"] = "avi_icon.png",
        ["m4v"] = "avi_icon.png",

        ["mp3"] = "mp3_icon.png", ["wav"] = "mp3_icon.png", ["flac"] = "mp3_icon.png",
        ["aac"] = "mp3_icon.png", ["ogg"] = "mp3_icon.png", ["m4a"] = "mp3_icon.png",
        ["amr"] = "mp3_icon.png", ["wma"] = "mp3_icon.png",

        ["pdf"] = "pdf_icon.png",
        ["doc"] = "doc_icon.png", ["docx"] = "doc_icon.png", ["rtf"] = "doc_icon.png", ["wps"] = "doc_icon.png",
        ["xls"] = "xls_icon.png", ["xlsx"] = "xls_icon.png", ["csv"] = "xls_icon.png",
        ["ppt"] = "ppt_icon.png", ["pptx"] = "ppt_icon.png",
        ["txt"] = "txt_icon.png", ["log"] = "txt_icon.png",
        ["md"] = "md_icon.png",
        ["pages"] = "pages_icon.png", ["numbers"] = "numbers_icon.png", ["key"] = "key_icon.png",
        ["ofd"] = "ofd_icon.png", ["vsd"] = "vsd_icon.png", ["xmind"] = "xmind_icon.png",
        ["ics"] = "ics_icon.png", ["vcf"] = "vcf_icon.png", ["lrc"] = "lrc_icon.png",
        ["vmsg"] = "vmsg_icon.png",

        ["zip"] = "zip_icon.png", ["rar"] = "rar_icon.png", ["7z"] = "7z_icon.png",
        ["gz"] = "gz_icon.png", ["tgz"] = "gz_icon.png", ["tar"] = "zip_icon.png",

        ["apk"] = "apk_icon.png", ["exe"] = "exe_icon.png", ["msi"] = "exe_icon.png",
        ["jar"] = "jar_icon.png", ["dmg"] = "dmg_icon.png", ["atlas"] = "atlas_icon.png",

        ["psd"] = "psd_icon.png", ["ai"] = "ai_icon.png", ["dwg"] = "dwg_icon.png",
        ["theme"] = "theme_icon.png", ["torrent"] = "torrent_icon.png",

        ["html"] = "html_icon.png", ["htm"] = "html_icon.png",
        ["js"] = "js_icon.png", ["mjs"] = "js_icon.png",
        ["json"] = "lang-json.png", ["jsonc"] = "lang-json.png",
        ["xml"] = "lang-xml.png", ["yml"] = "lang-yaml.png", ["yaml"] = "lang-yaml.png",
        ["css"] = "lang-css.png", ["less"] = "lang-less.png", ["sass"] = "lang-sass.png",
        ["scss"] = "lang-sass.png", ["vue"] = "lang-vue.png",
        ["ts"] = "lang-typescript.png", ["tsx"] = "lang-react.png",
        ["jsx"] = "lang-react.png",

        ["c"] = "lang-c.png", ["h"] = "lang-c.png",
        ["cpp"] = "lang-cpp.png", ["cc"] = "lang-cpp.png", ["cxx"] = "lang-cpp.png", ["hpp"] = "lang-cpp.png",
        ["cs"] = "lang-csharp.png", ["py"] = "lang-python.png", ["java"] = "lang-java.png",
        ["rb"] = "lang-ruby.png", ["php"] = "lang-php.png", ["go"] = "lang-go.png",
        ["sql"] = "lang-sql.png", ["db"] = "lang-sql.png",
        ["sh"] = "lang-shell.png", ["bash"] = "lang-shell.png", ["zsh"] = "lang-shell.png",
        ["ps1"] = "lang-powershell.png", ["bat"] = "lang-powershell.png", ["cmd"] = "lang-powershell.png",
        ["config"] = "lang-config.png", ["ini"] = "lang-config.png", ["conf"] = "lang-config.png",
        ["toml"] = "lang-config.png", ["properties"] = "lang-config.png", ["env"] = "lang-config.png",
        ["jade"] = "lang-jade.png", ["pug"] = "lang-jade.png",
    };

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => Load(Resolve(value as string ?? string.Empty));

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    public static string Resolve(string fileName)
    {
        var dot = fileName.LastIndexOf('.');
        if (dot < 0 || dot == fileName.Length - 1)
        {
            return DefaultIcon;
        }

        var ext = fileName[(dot + 1)..].Trim().ToLowerInvariant();
        return ExtensionMap.TryGetValue(ext, out var icon) ? icon : DefaultIcon;
    }

    private static BitmapImage? Load(string iconFile)
    {
        return Cache.GetOrAdd(iconFile, static name =>
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri($"pack://application:,,,/Assets/FileIcons/{name}", UriKind.Absolute);
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 40;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch
            {
                return null;
            }
        });
    }
}
