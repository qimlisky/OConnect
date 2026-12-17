using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OConnect.Core.Models;

namespace OConnect.Core.Net;

/// <summary>
/// 从手机拉「应用白名单」：<c>GET http://&lt;手机&gt;:8080/data/all_white_app</c>。
///
/// <para><b>[!!!] 这条路不是 DBS，是手机上的 HTTP 数据服务。</b></para>
///
/// <para>依据：官方 PC 端脚本里初始化应用列表时，就是对这个地址发一个 GET，拿到数据后
/// 派发「应用列表已就绪」事件；端口取自设备的 <c>http_msg</c>（缺省 8080）。</para>
///
/// <para>响应是**两层** JSON：外层 <c>{"code":200,"data":"…字符串…"}</c>，
/// 内层字符串再解一次得到 <c>{"all_white_app":{"&lt;componentName&gt;":{"name":"微信","icon":"&lt;base64&gt;"}}}</c>。
/// 键就是发起应用投屏要用的 <c>componentName</c>，图标是 WebP 的裸 base64（本仓暂不渲染）。</para>
///
/// <para>真机实测（OPPO 手机，192.168.1.10:8080）：HTTP 200、260897 B、条目以
/// <c>com.xunmeng.pinduoduo</c> 这种**包名**为键。</para>
/// </summary>
public static class PhoneAppListClient
{
    /// <summary>手机 HTTP 数据服务的默认端口（设备 <c>http_msg</c> 缺省值，取自官方代码）。</summary>
    public const int DefaultPort = 8080;

    /// <summary>应用白名单路径（官方 <c>j.b.PHONE_APP</c>）。</summary>
    public const string AppListPath = "/data/all_white_app";

    private static readonly HttpClient Http = new()
    {
        // 手机端这个 HTTP 服务不认 keep-alive 的话会拖住后续请求，4s 足够局域网。
        Timeout = TimeSpan.FromSeconds(8),
    };

    /// <summary>拉一份应用列表。失败抛异常（调用方负责记日志），空列表不算失败。</summary>
    public static async Task<List<PhoneAppItem>> FetchAsync(
        string address, int port = DefaultPort, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            throw new ArgumentException("address 为空", nameof(address));
        }

        var url = $"http://{address}:{port}{AppListPath}";
        using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Parse(body);
    }

    /// <summary>
    /// 解析上面那两层 JSON。**不依赖 <c>code</c> 字段**（出现过 200 也带 <c>code:0</c> 的机型），
    /// 只要内层找得到 <c>all_white_app</c> 就当成功。
    /// </summary>
    public static List<PhoneAppItem> Parse(string body)
    {
        var result = new List<PhoneAppItem>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return result;
        }

        string? inner = null;
        try
        {
            using var outer = JsonDocument.Parse(body);
            var root = outer.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data))
            {
                inner = data.ValueKind switch
                {
                    JsonValueKind.String => data.GetString(),
                    JsonValueKind.Object or JsonValueKind.Array => data.GetRawText(),
                    _ => null,
                };
            }
            else
            {
                inner = body;
            }
        }
        catch (JsonException)
        {
            return result;
        }

        if (string.IsNullOrWhiteSpace(inner))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(inner!);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            var apps = root.TryGetProperty(DataBusProtocol.PhoneAppListKey, out var list) ? list : root;
            if (apps.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in apps.EnumerateObject())
                {
                    var name = prop.Value.ValueKind == JsonValueKind.Object
                               && prop.Value.TryGetProperty("name", out var n)
                               && n.ValueKind == JsonValueKind.String
                        ? n.GetString()
                        : null;

                    var icon = prop.Value.ValueKind == JsonValueKind.Object
                               && prop.Value.TryGetProperty("icon", out var ic)
                               && ic.ValueKind == JsonValueKind.String
                        ? ic.GetString()
                        : null;

                    result.Add(new PhoneAppItem
                    {
                        Id = prop.Name,
                        Name = string.IsNullOrWhiteSpace(name) ? prop.Name : name!,
                        Package = DataBusProtocol.PackageOfComponent(prop.Name),
                        Icon = icon,
                    });
                }
            }
        }
        catch (JsonException)
        {
            // 手机偶尔回半截（大列表 + 弱网），这里只交回已解析的部分。
        }

        return result;
    }
}
