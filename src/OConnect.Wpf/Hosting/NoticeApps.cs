using OConnect.Core.Models;

namespace OConnect.Wpf.Hosting;

/// <summary>
/// 通知抬头上的「应用名」。
///
/// <para>用户 2026-12-14 要求：<b>通知不要显示包名，要显示应用名</b>。
/// 手机帧里 <c>AppName</c> 那一栏经常直接就是包名（<c>com.tencent.mm</c>），
/// Core 的 <see cref="NotificationItem.DisplayAppName"/> 只能在「AppName == PackageName」时把它清空，
/// 清空之后界面上就只剩一片空白。所以这里按包名翻成中文名，翻不出来就写成「手机通知」，
/// 反正不把包名摆到用户面前。</para>
///
/// <para>表比 WinUI 的 <c>ScrcpyViewModel.KnownAppLabels</c> 短一点：那份是给 scrcpy 选启动应用用的，
/// 这里只留通知栏常见的那批（聊天、支付、资讯、系统）。认不出的包名宁可显示「手机通知」，
/// 也不猜 —— 猜错比不显示更难受。</para>
/// </summary>
public static class NoticeApps
{
    /// <summary>
    /// 通知页「选择通知应用」置顶顺序：常见聊天软件（含短信）固定排在前面。
    /// 不在表里的应用统一返回 <see cref="int.MaxValue"/>，后面按显示名排序。
    /// </summary>
    private static readonly string[] CommonChatPackages =
    {
        "com.tencent.mm",             // 微信
        "com.tencent.mobileqq",       // QQ
        "com.tencent.wework",         // 企业微信
        "com.alibaba.android.rimet",  // 钉钉
        "com.ss.android.lark",        // 飞书
        "com.android.mms",            // 短信
        "com.oplus.mms",              // OPPO 短信
        "com.whatsapp",               // WhatsApp
        "org.telegram.messenger",     // Telegram
        "com.discord",                // Discord
    };

    /// <summary>常见聊天软件在列表里的置顶名次；不认识返回 <see cref="int.MaxValue"/>。</summary>
    public static int ChatRank(string? key)
    {
        var package = PackageOf(key);
        if (package.Length == 0)
        {
            return int.MaxValue;
        }

        for (var i = 0; i < CommonChatPackages.Length; i++)
        {
            if (string.Equals(CommonChatPackages[i], package, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    private static string PackageOf(string? key)
    {
        var value = key?.Trim() ?? string.Empty;
        var slash = value.IndexOf('/');
        return slash > 0 ? value[..slash] : value;
    }

    /// <summary>兜底名字：既没有应用名也翻不出包名时用它。</summary>
    public const string Fallback = "手机通知";

    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        // 聊天 / 支付 / 生活
        ["com.tencent.mm"] = "微信",
        ["com.tencent.mobileqq"] = "QQ",
        ["com.tencent.wework"] = "企业微信",
        ["com.alibaba.android.rimet"] = "钉钉",
        ["com.ss.android.lark"] = "飞书",
        ["com.whatsapp"] = "WhatsApp",
        ["org.telegram.messenger"] = "Telegram",
        ["com.discord"] = "Discord",
        ["com.tencent.androidqqmail"] = "QQ邮箱",
        ["com.eg.android.AlipayGphone"] = "支付宝",
        ["com.taobao.taobao"] = "淘宝",
        ["com.tmall.wireless"] = "天猫",
        ["com.jingdong.app.mall"] = "京东",
        ["com.pinduoduo"] = "拼多多",
        ["com.sina.weibo"] = "微博",
        ["com.xingin.xhs"] = "小红书",
        ["com.zhihu.android"] = "知乎",
        ["com.sdu.didi.psnger"] = "滴滴出行",
        ["com.autonavi.minimap"] = "高德地图",
        ["com.baidu.BaiduMap"] = "百度地图",
        ["com.sankuai.meituan"] = "美团",
        ["com.sankuai.meituan.takeoutnew"] = "美团外卖",
        ["me.ele"] = "饿了么",
        ["com.taobao.idlefish"] = "闲鱼",
        ["com.achievo.vipshop"] = "唯品会",
        ["com.unionpay"] = "云闪付",
        ["com.icbc"] = "中国工商银行",
        ["com.chinamworld.main"] = "中国建设银行",
        ["cmb.pb"] = "招商银行",

        // 视频 / 音乐 / 阅读 / 资讯
        ["com.ss.android.ugc.aweme"] = "抖音",
        ["com.ss.android.article.news"] = "今日头条",
        ["com.ss.android.article.video"] = "西瓜视频",
        ["com.smile.gifmaker"] = "快手",
        ["com.kuaishou.nebula"] = "快手极速版",
        ["tv.danmaku.bili"] = "哔哩哔哩",
        ["com.tencent.qqlive"] = "腾讯视频",
        ["com.qiyi.video"] = "爱奇艺",
        ["com.youku.phone"] = "优酷",
        ["com.tencent.qqmusic"] = "QQ音乐",
        ["com.netease.cloudmusic"] = "网易云音乐",
        ["com.tencent.weread"] = "微信读书",
        ["com.tencent.karaoke"] = "全民K歌",
        ["com.UCMobile"] = "UC浏览器",
        ["com.tencent.mtt"] = "QQ浏览器",
        ["com.baidu.searchbox"] = "百度",

        // 游戏
        ["com.miHoYo.Yuanshen"] = "原神",
        ["com.miHoYo.hkrpg"] = "崩坏：星穹铁道",
        ["com.miHoYo.Nap"] = "绝区零",
        ["com.tencent.tmgp.sgame"] = "王者荣耀",
        ["com.tencent.tmgp.pubgmhd"] = "和平精英",
        ["com.netease.party"] = "蛋仔派对",
        ["com.netease.mrzh"] = "明日之后",
        ["com.hypergryph.arknights"] = "明日方舟",

        // OPPO / 系统自带
        ["com.android.settings"] = "设置",
        ["com.oplus.camera"] = "相机",
        ["com.android.camera"] = "相机",
        ["com.coloros.gallery3d"] = "相册",
        ["com.android.gallery3d"] = "相册",
        ["com.android.contacts"] = "联系人",
        ["com.android.dialer"] = "电话",
        ["com.android.mms"] = "短信",
        ["com.oplus.mms"] = "短信",
        ["com.android.calendar"] = "日历",
        ["com.coloros.calendar"] = "日历",
        ["com.coloros.alarmclock"] = "时钟",
        ["com.android.deskclock"] = "时钟",
        ["com.coloros.calculator"] = "计算器",
        ["com.coloros.filemanager"] = "文件管理",
        ["com.coloros.notepad"] = "笔记",
        ["com.oplus.notepad"] = "笔记",
        ["com.coloros.weather2"] = "天气",
        ["com.android.vending"] = "Google Play",
        ["com.google.android.gm"] = "Gmail",
        ["com.google.android.youtube"] = "YouTube",
        ["com.android.systemui"] = "系统界面",
        ["android"] = "Android 系统",
    };

    /// <summary>
    /// 把 <paramref name="item"/> 的 <c>AppName</c> 换成能给人看的名字。
    /// 认不出来就写 <see cref="Fallback"/>；判重/静音用的包名不动（<c>NoticeAppKey</c> 优先取 PackageName）。
    /// </summary>
    public static void Normalize(NotificationItem item)
    {
        if (item is null)
        {
            return;
        }

        var label = Resolve(item.AppName, item.PackageName);
        item.AppName = string.IsNullOrWhiteSpace(label) ? Fallback : label;
    }

    /// <summary>手机给的应用名 &gt; 包名表 &gt; 应用名本身也是包名时查表 &gt; 空（表示「认不出来」）。</summary>
    public static string Resolve(string? appName, string? packageName)
    {
        var name = appName?.Trim() ?? string.Empty;
        var package = packageName?.Trim() ?? string.Empty;

        // 手机已经给了像样的名字（「微信」「OPPO 互传」），直接用。
        if (name.Length > 0 && !LooksLikePackage(name))
        {
            return name;
        }

        if (package.Length > 0 && Known.TryGetValue(package, out var byPackage))
        {
            return byPackage;
        }

        if (name.Length > 0 && Known.TryGetValue(name, out var byName))
        {
            return byName;
        }

        // 是包名但表里没有：宁可空着走兜底，也不把 com.xxx.yyy 摆出来。
        if (name.Length > 0 && LooksLikePackage(name))
        {
            return string.Empty;
        }

        return name;
    }

    /// <summary>像不像包名：带点、且全是 ASCII 字母数字和 <c>._-</c>（微信、OPPO 互传这类中文名不算）。</summary>
    public static bool LooksLikePackage(string value)
    {
        if (value.IndexOf('.') < 0)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }
}