using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using OHelper.Core.Cast;
using OHelper.Core.Models;

namespace OHelper.Core.Net;

/// <summary>
/// OPPO DataBus（DBR/DBS）报文构造。逐字节对照 2026-10-26 官方 PC 抓包
/// （官方抓包，手机->PC 的 OAFP 数据通道）。
///
/// 线上格式（官方 PC 实发）：
/// <code>
/// [u16 BE len][OAFP 头 3B: 0d 54 00][DBR 头 61B][DBS JSON]
/// </code>
/// DBR 头（big-endian，来自 <c>ik.c.d()</c> 与抓包互证）：
/// <code>
///  0  6B  originalAddr（本机 PDID）
///  6  8B  seq
/// 14  6B  localSrc
/// 20  6B  localDes（对端 PDID）
/// 26  1B  msgType（0x52 = 普通 topic 数据，0x2A = topic 同步，0x03 = 拓扑 hello）
/// 27  1B  version = 5
/// 28  2B  reserved = 0
/// 30  1B  0xFF
/// 31  4B  0x000000FF
/// 35  4B  0x000000FF
/// 39  4B  0x000000FF
/// 43  1B  1
/// 44  4B  destinationCount
/// 48  6B×n  destinations
///    4B  extraLength
///        extra
///        payload（UTF-8 JSON）
/// </code>
/// </summary>
public static class DataBusProtocol
{
    /// <summary>手机「投屏」入口判据所在的 topic。</summary>
    public const string MacConnectTopic = "Oplus_MacConnect";

    /// <summary>
    /// 「PC 端」DBS topic（手机侧 <c>com.oplus.linker.synergy.util.Config.DATABUS_TOPIC_PC</c>）。
    ///
    /// <para>手机 <c>publishClipMsg()</c>（ICDF 状态，key=<c>IcdfStatus</c>）按设备类型分发时
    /// deviceType=6 会用到它；但**剪贴板正文**不是走这里 —— 见 <see cref="LinkerConnectTopic"/>。</para>
    ///
    /// <para>官方 Windows 客户端的 <c>msg_topic_sync</c> 里**从不声明**这个 topic（它把 PC 当
    /// mac 那一路用 <c>Oplus_MacConnect</c>）。我们保留订阅只是为了兜 ICDF 状态，属无害冗余。</para>
    /// </summary>
    public const string PcConnectTopic = "Oplus_PcConnect";

    /// <summary>
    /// 「手机自己复制的内容」所在的 topic（手机侧 <c>ClipBoardDataBusScene.mOPtoPhoneTopic</c>）。
    ///
    /// <para>[!!] 反编译证据（<c>ClipBoardDataBusScene.java</c> 59-63 / 248-274）：
    /// <c>publishClipboardData(source)</c> 按 <c>source</c> 分派 ——
    /// <c>"phone"</c>（用户在手机上复制）→ <c>Oplus_LinkerConnect</c>；
    /// <c>"macos"/"windows"/"pc_on_pad"</c> → <c>Oplus_MacConnect</c>。
    /// 也就是说手机→PC 的那条 <c>clipboard_data</c> **根本不在 MacConnect 上**，
    /// 只订阅 MacConnect/PcConnect 永远收不到。</para>
    ///
    /// <para>注意方向别搞反：本机（PC）往手机上推剪贴板仍走 <c>Oplus_MacConnect</c>
    /// （source=windows），那条已经实测可用，不要改。</para>
    /// </summary>
    public const string LinkerConnectTopic = "Oplus_LinkerConnect";

    /// <summary>
    /// 投屏（ODMF）能力通告 topic。官方 PC 在 <c>msg_topic_sync</c> 里把它同时声明为
    /// pub 与 sub，然后在本 topic 上发 <c>cast_ability_sync</c>（抓包 #21~#26）。
    /// </summary>
    public const string CastTopic = "Oplus_Cast";

    public const byte MsgTypeTopologyHello = 0x03;
    public const byte MsgTypeTopicSync = 0x2A;
    public const byte MsgTypeDataSync = 0x51;
    public const byte MsgTypeTopicData = 0x52;

    /// <summary>OAFP 用户数据帧的 3 字节头（抓包中所有 DBS 帧都是它）。</summary>
    // private static readonly byte[] OafpDataHeader = { 0x0D, 0x54, 0x00 };

    /// <summary>
    /// DataBus 用的 AF 会话号。抓包中每条 DBS 帧的 AF 头都是 <c>0d 54</c>：
    /// <c>sessionId = (0x0d &amp; 0x0f) &lt;&lt; 6 | (0x54 &gt;&gt; 2) = 853</c>，frag=0。
    /// </summary>
    public const int AfSessionId = 853;

    /// <summary>DBS 帧体在 DBR 之前还有一个 <c>0x00</c>（抓包逐字节如此，含义未定，先照抄）。</summary>
    private const byte DataBusChannel = 0x00;

    /// <summary>投屏可用时上报的版本号：官方 PC 报 16.2.20（三段数字，远高于手机 3.1.0 阈值）。</summary>
    public const string ClientVersionWhenCastSupported = "16.2.20";

    /// <summary>
    /// 「本版本不支持投屏」时上报的版本号（低于手机侧 3.1.0 阈值）。
    /// </summary>
    /// <remarks>
    /// [!!!] 为什么把版本一起降：手机 <c>MacDetailFragment.initMacClientInfo()</c> / <c>updateMirrorPreference()</c> 的判据是
    /// <code>
    /// mIsNewMacClient = (CastAbility == null || CastAbility &lt; 1000)
    ///                     ? compareVersionParts(MacClientVersion, 3,1,0)   // deviceType==6（PC）用 3.1.0
    ///                     : true;
    /// mMirrorPreference.setVisible(mIsNewMacClient);
    /// </code>
    /// 也就是「CastAbility≥1000 **或** 版本够新」两者之一成立，投屏入口就显示。
    /// 只把 <c>CastAbility</c> 置 0 还不够 —— 16.2.20 会让版本分支直接判 true，手机上照样有投屏按钮。
    /// 所以声明不支持投屏时，版本必须一起落到阈值以下。
    /// <para>该版本号只被这一个显隐判据使用（对 opsynergy_jadx3 全量 grep：只有
    /// <c>MacDetailFragment</c> / <c>BaseMacViewModel</c> 读它）。文件互传、剪贴板、通知各自走
    /// <c>crossdeviceClipboardVersion</c> / LAN HTTP / <c>Notice_*</c>，不依赖这个版本号。</para>
    /// </remarks>
    public const string ClientVersionWhenCastUnsupported = "3.0.9";

    /// <summary>实际要上报的 PC 版本号，随 <see cref="CastCapability.Supported"/> 切换。</summary>
    public static string ClientVersion
        => CastCapability.Supported ? ClientVersionWhenCastSupported : ClientVersionWhenCastUnsupported;

    /// <summary>
    /// 投屏能力值（<c>CastAbility</c> / <c>GameCastAbility</c> / <c>ScreenShareAbility</c> 同值）：
    /// 手机侧 <c>IsSupportCastVersion = 1000</c>，低于 1000 即「不支持投屏」。
    /// </summary>
    public static int CastAbilityValue => CastCapability.Supported ? 1000 : 0;

    /// <summary>`{"key":"MacClientVersion","value":"16.2.20"}`。</summary>
    public static string BuildMacClientVersionPayload()
        => "{\"key\":\"MacClientVersion\",\"value\":\"" + ClientVersion + "\"}";

    /// <summary>
    /// `{"key":"pcAbility","value":{…}}`。字段必须与官方逐字一致：
    /// 手机 <c>MacSceneManager.dealwithPcAbility()</c> 少一个字段就抛 JSONException，属性不落库。
    /// </summary>
    public static string BuildPcAbilityPayload()
    {
        var osVersion = Environment.OSVersion.Version;
        var version = osVersion.Build > 0
            ? $"{osVersion.Major}.{osVersion.Minor}.{osVersion.Build}"
            : "10.0.26100";

        // [!!!] 2026-11-19 定案：**所有值必须是字符串**。
        //   手机 MacSceneManager.dealwithPcAbility()（反编译 :1075-1096）对 9 个键一律
        //   调 org.json.JSONObject.getString(...)，连 CastAbility / GameCastAbility /
        //   Synergy_CastUnlock_Version 这种语义上是数字的也照样 getString。
        //   Android 的 org.json 里 getString 遇到 Integer 会抛
        //   "Value 0 at CastAbility of type java.lang.Integer cannot be converted to String"，
        //   而 dealwithPcAbility 是**整包 try/catch**：一个键类型不对，整个 pcAbility 全部丢弃
        //   ⇒ 手机不知道 PC 支持剪贴板（crossdeviceClipboardVersion）、不知道通知能力，
        //   于是永远不建剪贴板场景、不跑 findProvider。这就是「手机→PC 剪贴板一直不行」的根因。
        return "{\"key\":\"pcAbility\",\"value\":{"
             + "\"PCVersion\":\"" + ClientVersion + "\","
             // 手机 MacSceneManager.dealwithPcAbility() 会把这三项写进设备属性表，
             // MacDetailFragment 用 CastAbility 判「显不显示投屏入口」——所以不支持投屏时一律报 "0"。
             + "\"CastAbility\":\"" + CastAbilityValue + "\","
             + "\"GameCastAbility\":\"" + CastAbilityValue + "\","
             + "\"Synergy_CastUnlock_Version\":\"2000\","
             // 与 clipboard_state_* 里的能力号保持一致（手机只认字面量 "1000"，见 ClipboardVersion）。
             + "\"crossdeviceClipboardVersion\":\"" + ClipboardVersion + "\","
             // ScreenShareAbility（「投屏+文件共享」这一路的能力）同 CastAbility，一起报 "0"。
             + "\"ScreenShareAbility\":\"" + CastAbilityValue + "\","
             // Notice_ClipBoard 是「PC 侧剪贴板同步开关」的镜像值：报 "1"（本机确实在同步，
             // PC→手机 已经实测可用），手机才会把 PC 记成「可剪贴板互通」的设备。
             + "\"Notice_ClipBoard\":\"1\","
             // [!!!] Notice_CrossDevice 是「PC 侧通知同步开关」：官方抓包里就是 "1"（
             //   官方抓包 的 pcAbility 原文：
             //   `"Notice_ClipBoard":1,"Notice_CrossDevice":1`）。报 "0" 时手机不会把通知推到 PC，
             //   这是「手机通知到电脑」整条链路的开闸条件。
             + "\"Notice_CrossDevice\":\"1\","
             + "\"Notice_MaterialFlow\":\"1\","
             + "\"ScreenShareArrange\":\"0\","
             + "\"Synergy_CastUnlock_Mode\":\"every\","
             + "\"OSType\":\"windows\","
             + "\"OSVersion\":\"" + version + "\""
             + "}}";
    }

    public static string BuildCastUnlockModePayload()
        => "{\"key\":\"Synergy_CastUnlock_Mode\",\"value\":\"every\"}";

    public static string BuildCastUnlockVersionPayload()
        => "{\"key\":\"Synergy_CastUnlock_Version\",\"value\":\"2000\"}";

    /// <summary>
    /// <c>clipboard_state_first_time</c> / <c>clipboard_state_active</c>：连接建立时的剪贴板能力/开关注册。
    ///
    /// <para>payload 形状来自官方 Windows 客户端脚本（按实测形状构造）：
    /// <c>{key:"clipboard_state_first_time", value: JSON.stringify({crossdeviceClipboardVersion, source, state})}</c>，
    /// value 是**字符串化的 JSON**（手机 `MacSceneManager.insertPcClipboardInfo` 用 <c>getString</c> 取出来再 parse）。</para>
    ///
    /// <para>两个 key 手机端都认：`clipboard_state_first_time` → <c>SceneDispatcher.dispatch(91)</c> →
    /// <c>insertPcClipboardInfo</c>；`clipboard_state_active` 走原生同一条路径（Java 侧无 handler）。
    /// 官方在「开关变化 / 已连接」时发 active，我们两条都发，尽量覆盖触发时机。</para>
    /// </summary>
    public static string BuildClipboardStatePayload(int state = 1, string key = "clipboard_state_first_time")
        => "{\"key\":\"" + key + "\",\"value\":\"{\\\"crossdeviceClipboardVersion\\\":\\\""
         + ClipboardVersion
         + "\\\",\\\"source\\\":\\\"" + ClipboardSource + "\\\",\\\"state\\\":"
         + (state == 0 ? 0 : 1) + "}\"}";

    public const string ClipboardStateFirstTimeKey = "clipboard_state_first_time";
    public const string ClipboardStateActiveKey = "clipboard_state_active";

    /// <summary>
    /// 设备属性直发：<c>{"key":"&lt;属性 id&gt;","value":"&lt;值&gt;"}</c>。
    ///
    /// <para>证据链：手机 <c>ClipboardDataUtil.getClipboardSynergyDeviceInfo</c> 判断设备是否支持剪贴板，
    /// 读的是**设备属性表**里的 <c>crossdevice_clipboard_version == "1000"</c>（`Config.CLIPBOARD_VERSION_INSERT_DB`，
    /// 属性 id 121）、<c>crossdevice_clipboard_source</c>（112）、<c>crossdevice_clipboard_state</c>（119）。
    /// 而 Java 反编译里**没有任何一处写入**这三条属性（全仓只有读取）⇒ 写入一定发生在 DBS 落地一侧
    /// （<c>ONetDbsReceiver</c>/devicekit native）：PC 发什么 key，它就按 key 存成设备属性。
    /// 所以除了 <c>clipboard_state_first_time</c> 那种嵌套写法，还要把三条属性按**原 key 名**各发一条。</para>
    /// </summary>
    public static string BuildDevicePropertyPayload(string key, string value)
        => "{\"key\":\"" + key + "\",\"value\":\"" + value + "\"}";

    /// <summary>剪贴板三件套属性 id（手机 <c>com.oplus.linker.synergy.util.Config</c> 原值）。</summary>
    public const string ClipVersionProperty = "crossdevice_clipboard_version";
    public const string ClipSourceProperty = "crossdevice_clipboard_source";
    public const string ClipStateProperty = "crossdevice_clipboard_state";

    /// <summary>
    /// [!!] 剪贴板能力版本，**必须是 "1000"**。
    ///
    /// 手机 <c>ClipboardDataUtil.getClipboardSynergyDeviceInfo</c> 是拿设备属性
    /// <c>crossdevice_clipboard_version</c> 和字面量 <c>"1000"</c> 做**严格相等**判断：
    /// <code>
    /// if (id == "crossdevice_clipboard_version" &amp;&amp; value == "1000") z = true;
    /// …
    /// if (z) ClipInfoBean(deviceType, source, state) else ClipInfoBean(deviceType, "", state)
    /// </code>
    /// 不等于 <c>"1000"</c> 时 <c>source</c> 被清空 ⇒ 手机走**旧 gRPC 路径**（<c>createClipboardInit</c>），
    /// 且 <c>ClipBoardDataBusScene.sendClipboardData</c> 的
    /// <c>deviceSource.contains(bean.getSource())</c> 一定不成立 ⇒ 我们发的 clipboard_data 被丢掉。
    /// （之前写 1200 是照抄 PC 端脚本 的能力号，但那条路手机只记日志、不参与比较。）
    /// </summary>
    public const string ClipboardVersion = "1000";

    /// <summary>
    /// [!!] 单条剪贴板文本的上限（字符）。DBS 帧长度是 **u16**（最大 65535），
    /// 加上 DBR 头、JSON 转义（<c>\n</c>→<c>\\n</c> 会翻倍）和安全余量，8000 字符是稳妥值。
    /// 超过就不发：宁可让用户手动传，也不要在 DBS 层被截成一个损坏的 JSON（手机侧解析异常且无日志）。
    /// </summary>
    public const int MaxClipboardTextLength = 8000;

    /// <summary>
    /// <c>Oplus_MacConnect</c> 上的 <c>clipboard_data</c> —— **PC 把本机剪贴板推给手机**。
    ///
    /// 结构（手机 <c>ClipBoardDataBusScene.publishClipboardData</c> 反向推出，Gson 按字段声明序）：
    /// <code>
    /// {"key":"clipboard_data",
    ///  "value":"{\"crossdeviceClipboardVersion\":\"1000\",
    ///            \"data\":{\"text\":{\"content\":\"…\",\"encoding\":\"UTF-8\"}},
    ///            \"source\":\"windows\"}"}
    /// </code>
    /// 三处都不能省：
    /// <list type="bullet">
    ///   <item><c>value</c> 是**二次编码的字符串**（不是嵌套对象），手机取 key 之后自己再 parse 一次；</item>
    ///   <item><c>source</c> 必须等于我们在 <c>clipboard_state_*</c> 里声明的
    ///         <c>crossdevice_clipboard_source</c>（这里用 <c>windows</c>）。手机
    ///         <c>sendClipboardData</c> 用 <c>deviceSource.contains(bean.source)</c> 过滤回环，
    ///         **缺 source 就是 null，contains(null) 恒为 false ⇒ 整条丢掉**（上一版就死在这）；
    ///   </item>
    ///   <item><c>encoding</c> 手机侧 <c>TextBean</c> 自带，缺了不影响取值，但保持一致便于排查。</item>
    /// </list>
    /// </summary>
    public static string BuildClipboardDataPayload(string text)
    {
        var inner = "{\"crossdeviceClipboardVersion\":\"" + ClipboardVersion + "\","
                  + "\"data\":{\"text\":{\"content\":\"" + EscapeJsonString(text)
                  + "\",\"encoding\":\"UTF-8\"}},"
                  + "\"source\":\"" + ClipboardSource + "\"}";

        return "{\"key\":\"clipboard_data\",\"value\":\"" + EscapeJsonString(inner) + "\"}";
    }

    /// <summary>
    /// <c>IcdfStatus</c> = <c>Init</c>：告诉手机「PC 侧剪贴板的 ICDF 场景已就绪」。
    ///
    /// <para>出处（手机 <c>ClipBoardDataBusScene.createClipboardPublisher</c>）：
    /// <c>publishClipMsg(value, dvd, topic)</c> 把 <c>DataBusMessage.key</c> 固定成
    /// <c>Config.KEY_CAST_FILESHARE_ICDF_STATUS</c> = <c>"IcdfStatus"</c>，
    /// value 取 <c>Config.DATABUS_CLIPBOARD_INIT</c> = <c>"Init"</c>，topic 按 deviceType 选
    /// （6 ⇒ <c>Oplus_PcConnect</c>）。握手三步是 <c>Init → Ready → 推 clipboard_data</c>：
    /// 手机 <c>ICDFSceneManager.execute(29)</c> 会用 <c>DATABUS_CLIPBOARD_READY</c> = <c>"Ready"</c>
    /// 再发一次，之后才由 <c>publishClipboardData(source)</c> 把手机剪贴板推出来。</para>
    ///
    /// <para>所以我们只差这一条 <c>Init</c>：手机没收到它就不会进 <c>createClipBoardScene</c>
    /// （<c>ICDFSceneManager.execute(11 INIT_ICDF_CLIPBOARD)</c> / <c>execute(28)</c>），
    /// 也就永远不会把剪贴板发给我们 —— 这正是 11-19 日志里「10 条解密成功、零条 clipboard_data」的原因。</para>
    /// </summary>
    public static string BuildIcdfStatusInitPayload()
        => "{\"key\":\"IcdfStatus\",\"value\":\"Init\"}";

    /// <summary>
    /// 我们在 <c>crossdevice_clipboard_source</c> 里声明的来源标识（PC 端固定 <c>windows</c>，
    /// 手机端常量 <c>Config.CLIPBOARD_SOURCE_WINDOWS</c>）。<c>clipboard_data.source</c> 必须与它一致。
    /// </summary>
    public const string ClipboardSource = "windows";

    /// <summary>
    /// <c>clipboard_state_active</c>：同步开关的**实时**状态（区别于连接时的
    /// <see cref="BuildClipboardStatePayload"/> 那条 first_time）。用户在设置页拨开关时发，
    /// 手机据此启停它的剪贴板监听（<c>ClipBoardSwitchOn/Off</c>）。
    /// </summary>
    public static string BuildClipboardStateActivePayload(bool enabled)
    {
        var state = enabled ? 1 : 0;
        var inner = "{\"crossdeviceClipboardVersion\":\"" + ClipboardVersion + "\","
                  + "\"source\":\"" + ClipboardSource + "\",\"state\":" + state + "}";

        return "{\"key\":\"clipboard_state_active\",\"value\":\"" + EscapeJsonString(inner) + "\"}";
    }

    public static string BuildBatteryPayload(int level = 70, int charging = 0)
        => "{\"key\":\"batteryInfo\",\"value\":\"{\\\"batteryLevel\\\":" + level
         + ",\\\"batteryCharging\\\":" + charging + "}\"}";

    /// <summary>
    /// DBS 消息级加密声明。默认 <c>true</c>（与官方抓包逐字一致、行为不变）。
    ///
    /// <para><b>实验开关</b> <c>OHELPER_DBS_PLAINTEXT=1</c> 改成 <c>false</c>：
    /// 手机端 <c>com.oplus.pantaconnect.datatrans.dbs.DbsMessage</c> 的 builder 默认
    /// <c>encryption=true</c>，而 <c>getEncryption()</c> 在整个反编译树里<b>没有任何 Java 调用点</b>
    /// ⇒ 加密决策在 SDK/native 层，很可能受 topic_sync 的对端能力声明影响。
    /// 若改成 false 后 A0 dump 里出现 <c>{"key":"phone_start_mirror"...}</c> 明文，
    /// 「零点击 + 连接不投屏」当场闭环，不必补 AF 配对。</para>
    /// <para>官方 PC 下发的 <c>rsp_odmf_key</c> 本身就是<b>明文 JSON</b>
    /// （官方抓包 里可直接读到），所以下行声明 false 不会破坏既有链路。</para>
    /// </summary>
    public static string DbsEncryptLiteral =>
        string.Equals(Environment.GetEnvironmentVariable("OHELPER_DBS_PLAINTEXT"), "1",
            StringComparison.Ordinal) ? "false" : "true";

    /// <summary>
    /// 一条普通 topic 数据（msgType=0x52）的 DBS JSON。
    /// 字段顺序与 Gson pretty-printing（tab 缩进）逐字对照抓包，改顺序可能被手机端忽略。
    /// </summary>
    public static string BuildTopicDataJson(string topic, string payloadJson, string messageId = "default")
    {
        return "{\n"
             + "\t\"dbs_msg_topic\":\t{\n"
             + "\t\t\"dbs_topic_name\":\t\"" + topic + "\",\n"
             + "\t\t\"dbs_topic_tag\":\t0\n"
             + "\t},\n"
             + "\t\"dbs_msg_to_device\":\t\"\",\n"
             + "\t\"dbs_msg_priority\":\t1,\n"
             + "\t\"dbs_msg_type\":\t\"msg_normal_topic_data\",\n"
             + "\t\"dbs_msg_id\":\t\"" + messageId + "\",\n"
             + "\t\"dbs_msg_encrypt\":\t" + DbsEncryptLiteral + ",\n"
             + "\t\"dbs_msg_payload\":\t\"" + EscapeJsonString(payloadJson) + "\"\n"
             + "}";
    }

    /// <summary>
    /// `msg_topic_sync`：声明本机在 <c>Oplus_MacConnect</c> 上是 publisher，手机才会把
    /// 后续 topic 数据派发给 <c>MacDbsReceiver</c>。抓包原文（官方 PC）：
    /// pub = [Oplus_MacConnect, …SyncNotification_Subscriber]，sub = […Publisher, Oplus_MacConnect]。
    ///
    /// 官方是**分三步**推进的，顺序在 官方抓包 里逐条可见：
    /// <list type="number">
    ///   <item>#01：只声明 MacConnect（本次 <c>pubCast=false, subCast=false</c>）；</item>
    ///   <item>#21：pub 追加 <c>Oplus_Cast</c>（<c>pubCast=true, subCast=false</c>）；</item>
    ///   <item>#22：sub 也追加 <c>Oplus_Cast</c>（两项都为 true），随后才是 cast_ability_sync。</item>
    /// </list>
    /// </summary>
    public static string BuildTopicSyncJson(bool pubCast = false, bool subCast = false, bool? subPc = null)
    {
        var pub = new StringBuilder();
        pub.Append("\t\t\"pub\":\t[{\n")
           .Append("\t\t\t\t\"dbs_topic_name\":\t\"").Append(MacConnectTopic).Append("\",\n")
           .Append("\t\t\t\t\"dbs_topic_tag\":\t0\n")
           .Append("\t\t\t}, {\n")
           .Append("\t\t\t\t\"dbs_topic_name\":\t\"Oplus_HeySynergy_PcConnect_SyncNotification_Subscriber\",\n")
           .Append("\t\t\t\t\"dbs_topic_tag\":\t0\n")
           .Append("\t\t\t}");
        if (pubCast)
        {
            pub.Append(", {\n")
               .Append("\t\t\t\t\"dbs_topic_name\":\t\"").Append(CastTopic).Append("\",\n")
               .Append("\t\t\t\t\"dbs_topic_tag\":\t0\n")
               .Append("\t\t\t}");
        }
        pub.Append("],\n");

        var sub = new StringBuilder();
        sub.Append("\t\t\"sub\":\t[{\n")
           .Append("\t\t\t\t\"dbs_topic_name\":\t\"Oplus_HeySynergy_PcConnect_SyncNotification_Publisher\",\n")
           .Append("\t\t\t\t\"dbs_topic_tag\":\t0\n")
           .Append("\t\t\t}, {\n")
           .Append("\t\t\t\t\"dbs_topic_name\":\t\"").Append(MacConnectTopic).Append("\",\n")
           .Append("\t\t\t\t\"dbs_topic_tag\":\t0\n")
           .Append("\t\t\t}");
        if (subCast)
        {
            sub.Append(", {\n")
               .Append("\t\t\t\t\"dbs_topic_name\":\t\"").Append(CastTopic).Append("\",\n")
               .Append("\t\t\t\t\"dbs_topic_tag\":\t0\n")
               .Append("\t\t\t}");
        }

        // PC topic 只订阅不发布：官方 Windows 客户端不声明它，这里保留只为兜 ICDF 的 IcdfStatus。
        // 默认开；出问题时用 OHELPER_DBS_PC_TOPIC=0 立刻退回旧的 topic 声明（不用改代码）。
        var wantPc = subPc ?? !string.Equals(
            Environment.GetEnvironmentVariable("OHELPER_DBS_PC_TOPIC"), "0", StringComparison.Ordinal);
        if (wantPc)
        {
            sub.Append(", {\n")
               .Append("\t\t\t\t\"dbs_topic_name\":\t\"").Append(PcConnectTopic).Append("\",\n")
               .Append("\t\t\t\t\"dbs_topic_tag\":\t0\n")
               .Append("\t\t\t}");
        }

        // [!!!] 手机→PC 剪贴板的正牌 topic（见 LinkerConnectTopic 的注释）。
        // 手机 publishClipboardData("phone") 只发这里；漏了它就是「手机复制了、PC 一点动静都没有」。
        // 默认开；万一这条声明反而让手机端异常，用 OHELPER_DBS_LINKER_TOPIC=0 即时退回。
        var wantLinker = subPc is null && !string.Equals(
            Environment.GetEnvironmentVariable("OHELPER_DBS_LINKER_TOPIC"), "0", StringComparison.Ordinal);
        if (wantLinker)
        {
            sub.Append(", {\n")
               .Append("\t\t\t\t\"dbs_topic_name\":\t\"").Append(LinkerConnectTopic).Append("\",\n")
               .Append("\t\t\t\t\"dbs_topic_tag\":\t0\n")
               .Append("\t\t\t}");
        }

        sub.Append("]\n");

        return "{\n"
             + "\t\"dbs_msg_to_device\":\t\"\",\n"
             + "\t\"dbs_msg_priority\":\t1,\n"
             + "\t\"dbs_msg_type\":\t\"msg_topic_sync\",\n"
             + "\t\"dbs_msg_encrypt\":\t" + DbsEncryptLiteral + ",\n"
             + "\t\"dbs_msg_payload\":\t{\n"
             + pub
             + sub
             + "\t}\n"
             + "}";
    }

    /// <summary>
    /// `Oplus_Cast` 上的 <c>cast_ability_sync</c>（抓包 #23~#26）。
    /// 注意它的 <c>value</c> 是**二次编码的字符串**，不是 pcAbility 那种嵌套对象：
    /// <code>
    /// {"key":"cast_ability_sync","value":"{\"client_id\":-1,\"msg_body\":\"…\",\"msg_cmd\":\"…\",\"msg_type\":0,\"msg_value\":0}"}
    /// </code>
    /// </summary>
    public static string BuildCastAbilitySyncPayload(string msgCmd, string msgBody, int clientId = -1)
    {
        var inner = "{\"client_id\":" + clientId + ","
                  + "\"msg_body\":\"" + EscapeJsonString(msgBody) + "\","
                  + "\"msg_cmd\":\"" + msgCmd + "\","
                  + "\"msg_type\":0,"
                  + "\"msg_value\":0}";
        return "{\"key\":\"cast_ability_sync\",\"value\":\"" + EscapeJsonString(inner) + "\"}";
    }

    /// <summary>
    /// `pc_devicetype_supportodmf` 的 msg_body（抓包 #23 原文）：
    /// 告诉手机「PC 支持 ODMF 投屏」，字段名大小写与顺序按实测形状构造。
    ///
    /// <para>2026-11-19：本版本停用投屏，调用方传 <paramref name="pcSupportOdmf"/>=false ——
    /// 手机侧 <c>CastDeviceUtils.mIsPcSupportOdmf</c> 只在这条为 true 时才置位，
    /// 所以这是让手机**自己**把投屏标成「不支持」的唯一正门（比等它点了再失败更早、更明确）。</para>
    /// </summary>
    public static string BuildCastDeviceTypeSupportBody(bool pcSupportOdmf = true)
        => "{\"audioPath\":0,\"castComponent\":\"\",\"castMode\":0,\"device_type\":\"Win\","
         + "\"mirageFrom\":0,\"notifyKey\":\"\",\"pc_support_odmf\":" + (pcSupportOdmf ? "true" : "false") + "}";

    /// <summary>
    /// `Oplus_Cast` 上的 <c>rsp_odmf_key</c> —— **投屏能不能点动的分水岭**。
    ///
    /// 手机点「投屏」后会先发一条加密的 <c>req_odmf_key</c>（`payloadKind=0x04`，我方读不出内容），
    /// 只有收到本函数构造的应答，它才知道往哪连：
    /// <c>server_ip + port(7236) + odmf_auth_info(含我方 P-256 公钥)</c>。
    /// 实证：官方抓包里 rsp 在 37.755s 发出，手机 38.095s 才 SYN 到 7236 —— **间隔 340ms**，
    /// 说明是「收到 rsp 才连」，不是手机自己找过来的（`docs/投屏-完整链路实证-2026-10-30.md` §3）。
    ///
    /// 三层结构（帧 #6812 逐层反转义后的原文，字段顺序不改）：
    /// <code>
    /// {"key":"cast_ability_sync","value":"&lt;V1&gt;"}
    /// V1 = {"client_id":-1,"msg_body":"&lt;V2&gt;","msg_cmd":"rsp_odmf_key","msg_type":0,"msg_value":0}
    /// V2 = {"client_id":1,"odmf_auth_info":"&lt;V3&gt;","port":7236,"privacyProtect":false,"server_ip":"…"}
    /// V3 = 多行 JSON：{"auth_version":1,"id":"…","public_key":"MFkw…","timestamp":"…"}
    /// </code>
    /// 注意 V1 的 <c>client_id</c> 是 <b>-1</b>、V2 的是 <b>+1</b>（不是笔误，抓包如此）。
    /// </summary>
    /// <param name="serverIp">手机该连的地址：报 DataBus 这条连接上**对端看到的我方地址**。</param>
    /// <param name="port">固定 7236。</param>
    /// <param name="odmfAuthInfoJson">V3 原文，由 <see cref="OdmfServer.IssueAuthInfo"/> 生成（公钥必须是 7236 服务端当前轮那把）。</param>
    /// <param name="odmfAuthInfoJson">
    /// 传 <c>null</c> ⇒ **刻意不带 <c>odmf_auth_info</c> 字段**，用于「只修缓存、不开镜」的修复帧
    /// （见 <see cref="BuildOdmfKeyCacheRepairPayload"/>）。
    /// </param>
    public static string BuildOdmfKeyResponsePayload(string serverIp, int port, string? odmfAuthInfoJson,
                                                     string? componentName = null, string? notifyKey = null)
    {
        var authPart = odmfAuthInfoJson is null
            ? string.Empty
            : "\"odmf_auth_info\":\"" + EscapeJsonString(odmfAuthInfoJson) + "\",";

        // 应用投屏：官方 `processSinkFlow` 发的那条 rsp_odmf_key 还带 component_name / notifyKey
        // （phoneCast.exe 字符串序：cast_ability_sync / rsp_odmf_key / port / odmf_auth_info /
        //  server_ip / component_name / notifyKey / privacyProtect，
        //  随后 "[ScreenMirrorController] Windows have send processSinkFlow: rsp_odmf_key"）。
        // 这里**只在明确要投某个应用时**才加这两个字段；整屏投屏保持原样（一个字都不多）。
        var appPart = componentName is null
            ? string.Empty
            : "\"component_name\":\"" + EscapeJsonString(componentName) + "\","
              + "\"notifyKey\":\"" + EscapeJsonString(notifyKey ?? string.Empty) + "\",";

        var body = "{\"client_id\":1,"
                 + authPart
                 + appPart
                 + "\"port\":" + port + ","
                 + "\"privacyProtect\":false,"
                 + "\"server_ip\":\"" + EscapeJsonString(serverIp) + "\"}";

        return BuildCastAbilitySyncPayload("rsp_odmf_key", body);
    }

    /// <summary>
    /// [!!!] 「只修缓存、不开镜」的 <c>rsp_odmf_key</c>（2026-11-06 真机 + logcat 实证）。
    ///
    /// <para>手机端 <c>CastSceneManager.handleOdmfKeyReceived</c> 的顺序是：</para>
    /// <code>
    /// updateSignalServerPort(msg.getSignalServerPort());   // ← 无条件写入，**含 -1**
    /// updateOdmfAuthInfo(msg.getOdmfAuthInfo());           // ← 无条件写入
    /// if (port == -1 || authInfo == null) return false;    // ← 只有这里才决定开不开镜
    /// </code>
    ///
    /// <para>于是只要回过一次 <c>port=-1</c>，<c>CastDeviceUtils.mSignalServerPort</c> 这个
    /// **进程级单例**就被写成 -1，而 <c>CastSceneManager.stopMirror()</c> 第一句是
    /// <c>if (!hasCast()) return;</c>（<c>hasCast()</c> = 缓存端口 ≥ 0）—— 手机会
    /// **既认为在投屏、又拒绝执行停止**，CastService 残留 40+ 分钟不销毁，
    /// 用户再点「跨屏镜像」等于点一个坏掉的开关，PC 侧一个字节都收不到。</para>
    ///
    /// <para>本帧就是解药：<c>port</c> 给真正的 7236（缓存被修好、停止键恢复可用），
    /// 但**不带 auth_info** ⇒ <c>return false</c>，**不会开镜**。
    /// 与旧「无条件主动发 rsp」的区别就在这一点，别改成带 authInfo 的版本。</para>
    ///
    /// <para>[!!!] **2026-11-06 13:5x 起不再发送**（<c>OnetChannel</c> 已无调用点）——
    /// 它治的是「端口毒素」，而毒素的源头（我们回 <c>port=-1</c>）已经从发送出口删掉，
    /// 出问题的那个 hasCast 门也绕开了：现在用 <c>process_cast_conflict</c> →
    /// <c>stopAllMirror()</c> → <c>ICastApi.stopMirror()</c>（SDK 层，**不经过** <c>hasCast()</c>）。
    /// 理由是这帧本身有副作用：它是 <c>rsp_odmf_key</c>，手机会先走
    /// <c>activeBeforeCastActions()</c> 并把 <c>mSignalServerPort</c> 写成 7236 ⇒
    /// <c>hasCast()</c> 变真，等于凭空造出一个「在投屏」的观感。留着代码备查，别加回调用。</para>
    /// </summary>
    public static string BuildOdmfKeyCacheRepairPayload(string serverIp, int port)
        => BuildOdmfKeyResponsePayload(serverIp, port, null);

    /// <summary>
    /// [!!] `Oplus_Cast` 上的 <c>screen_cast_disconnect</c> —— **PC 主动宣告「投屏结束」**。
    ///
    /// 为什么非发不可：手机端 <c>CastManagerService</c> 只要还停在「投屏中」，
    /// 系统就**拒绝锁屏**（同时 <c>ComputerLinkActivity</c> 常驻、<c>DeviceManagerService</c> 被绑、
    /// <c>CastEngine/PcCastEngine</c> 不回落空闲）。官方 PC 能把手机放到「息屏但不锁屏」，
    /// 靠的就是这条 —— <c>phoneCast.exe</c> 里
    /// <c>CastWindow::onCloseClicked -> notifyCastDisconnect -> CastMessageManager::sendCastDisconnect</c>
    /// 走的就是它。**协商失败不会自动触发它**，所以我们失败后必须自己补上。
    ///
    /// 帧原文（官方抓包）：
    /// <code>
    /// dbs_msg_type = "msg_normal_topic_data"（与 rsp_odmf_key 同一层封装）
    /// payload = {"key":"cast_ability_sync","value":"{\"client_id\":-1,
    ///            \"msg_body\":\"{\"deviceType\":\"Win\",\"screenNumber\":1}\",
    ///            \"msg_cmd\":\"screen_cast_disconnect\",\"msg_type\":0,\"msg_value\":0}"}
    /// </code>
    /// 抓包里出现过两条，间隔 9.8s、<c>screenNumber</c> 分别是 1 和 0 ——
    /// 大概是每个 cast window 各一条，这里照抄这个两连发。
    /// </summary>
    /// <param name="screenNumber">抓包里见到的取值：<c>1</c>（第一条）与 <c>0</c>（9.8s 后的第二条）。</param>
    public static string BuildCastDisconnectPayload(int screenNumber)
    {
        var body = "{\"deviceType\":\"Win\",\"screenNumber\":" + screenNumber + "}";
        return BuildCastAbilitySyncPayload("screen_cast_disconnect", body);
    }

    /// <summary>
    /// 回手机「投屏分辨率查询」的报文（<c>cast_ability_sync / phone_supportodmf_screenresolution</c>）。
    ///
    /// <para><b>[!!] 这才是应用投屏真正的握手点。</b>取证（`phoneCast.exe` 的 <c>CastMessageManager</c>）：
    /// 手机每 10 秒推一条 <c>phone_supportodmf_screenresolution</c> 询问 PC 的分辨率；官方 PC 回一包
    /// 「resolutionRes」，字段是 <c>width</c> / <c>height</c> / <c>confirm_component</c>（日志原文
    /// <c>CastMessageManager resolutionRes width: {}, height: {}, confirm_component: {}</c>），
    /// 同一条结构里还有 <c>app_in_white_list</c> / <c>has_conflict</c>。
    /// <b>把 <c>confirm_component</c> 填成某个应用包名 ⇒ 手机开始投那个应用</b>；
    /// 空串 ⇒ 整屏（<c>mirage_from</c> / <c>castType</c> 那套不再需要）。</para>
    ///
    /// <para>[!] 我们之前「硬推 phone_start_mirror + castType=2」被手机完全忽略（2026-11-22 11:20 实测，
    /// 发出 317B 后手机零反应），就是因为方向反了：**投屏永远是手机发起、PC 只在回答里指定 component**。</para>
    /// </summary>
    public static string BuildResolutionReplyPayload(int width, int height, string? component, bool inWhiteList = true,
                                                     string msgCmd = "phone_supportodmf_screenresolution")
    {
        var body = "{\"width\":" + width
                   + ",\"height\":" + height
                   + ",\"confirm_component\":\"" + EscapeJsonString(component ?? string.Empty) + "\""
                   + ",\"app_in_white_list\":" + (inWhiteList ? "true" : "false")
                   + ",\"has_conflict\":false}";

        // client_id 用 0：手机自己那条询问用的就是 0（见 2026-11-22 11:29 明文），照抄。
        return BuildCastAbilitySyncPayload(msgCmd, body, clientId: 0);
    }

    /// <summary>
    /// **照抄手机那条询问、只改两处**，回给手机（这是目前证据最强的形状）。
    ///
    /// <para>2026-11-22 11:29 拿到手机询问的完整明文，字段顺序与取值：
    /// <code>
    /// {"app_in_white_list":false,"confirm_component":"","phone_is_fold_device":false,
    ///  "has_conflict":false,"phone_support_odmf":true,"phone_screen_resolution":"1272*2800",
    ///  "cast_scene_quality":"0*0*3*2","notify_key":""}
    /// </code>
    /// 之前我们自己拼的五字段包缺了 5 个字段（`phone_screen_resolution` / `cast_scene_quality` /
    /// `phone_is_fold_device` / `phone_support_odmf` / `notify_key`），手机零反应 —— 大概率就是
    /// 反序列化出来的结构不完整。所以这里原文回灌：只把 `app_in_white_list` 改 true、
    /// `confirm_component` 填包名，其余字段一个字节都不动。</para>
    /// </summary>
    /// <returns>提取不到手机原文结构时返回 null（调用方退回到 <see cref="BuildResolutionReplyPayload"/>）。</returns>
    public static string? BuildResolutionReplyFromAsk(string askRaw, string? component, int width, int height,
                                                      string msgCmd = "phone_supportodmf_screenresolution")
    {
        var body = ExtractResolutionBody(askRaw);
        if (body is null)
        {
            return null;
        }

        // 只动这两处（取值唯一，替换后仍保证 JSON 合法）。
        body = body.Replace("\"app_in_white_list\":false", "\"app_in_white_list\":true");
        body = body.Replace("\"confirm_component\":\"\"",
                            "\"confirm_component\":\"" + EscapeJsonString(component ?? string.Empty) + "\"");

        // 官方 PC 的 resolutionRes 日志里还有 width/height（`resolutionRes width: {}, height: {}`），
        // 手机原文没有这两项 —— 补在最前面。多余字段通常在反序列化时被忽略，风险低于少字段。
        var head = "{\"width\":" + width + ",\"height\":" + height;

        body = head + "," + body.TrimStart('{');

        return BuildCastAbilitySyncPayload(msgCmd, body, clientId: 0);
    }

    /// <summary>
    /// 从手机询问原文里剥出中间那层 <c>msg_body</c> 的 JSON 文本（三层转义逐层解开）。
    /// 找不到返回 null。
    /// </summary>
    private static string? ExtractResolutionBody(string askRaw)
    {
        if (string.IsNullOrEmpty(askRaw))
        {
            return null;
        }

        // 明文前面可能带几个非 JSON 的头部字节，从第一个 { 起算。
        var start = askRaw.IndexOf('{');
        if (start < 0)
        {
            return null;
        }

        var text = UnescapeLayers(askRaw[start..], 3);

        // 三层解开后 msg_body 已是普通 JSON 文本：{"app_in_white_list":false, ...}
        var at = text.IndexOf("{\"app_in_white_list\"", StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        // 该结构是平铺的（没有嵌套对象），第一个 } 就是结尾。
        var end = text.IndexOf('}', at);
        return end > at ? text[at..(end + 1)] : null;
    }

    /// <summary>逐层解掉 JSON 字符串转义（每条消息最多三层，够用）。</summary>
    private static string UnescapeLayers(string text, int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            text = text.Replace("\\\\", "\\").Replace("\\\"", "\"");
        }

        return text;
    }

    /// <summary>
    /// 从手机那条 <c>phone_supportodmf_screenresolution</c> 原文里挖它自己的屏幕尺寸
    /// （<c>phone_screen_resolution</c> 常见形如 <c>1080x1920</c> 或 <c>1080*1920</c>）。
    /// 挖不到返回 <c>(0,0)</c>，调用方用自己的兜底值。
    /// </summary>
    public static (int Width, int Height) ParsePhoneResolutionHint(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return (0, 0);
        }

        var at = raw.IndexOf("phone_screen_resolution", StringComparison.Ordinal);
        var hay = at >= 0 ? raw[at..] : raw;

        for (var i = 0; i + 3 < hay.Length; i++)
        {
            if (!char.IsDigit(hay[i]))
            {
                continue;
            }

            var w = 0;
            while (i < hay.Length && char.IsDigit(hay[i]) && w < 100000)
            {
                w = (w * 10) + (hay[i] - '0');
                i++;
            }

            if (i >= hay.Length || (hay[i] != 'x' && hay[i] != 'X' && hay[i] != '*'))
            {
                continue;
            }

            i++;
            var h = 0;
            while (i < hay.Length && char.IsDigit(hay[i]) && h < 100000)
            {
                h = (h * 10) + (hay[i] - '0');
                i++;
            }

            if (w >= 240 && h >= 240 && w <= 8000 && h <= 8000)
            {
                return (w, h);
            }
        }

        return (0, 0);
    }

    /// <summary>
    /// **旧路（已被实测证伪，保留备查）**：`castType=2` 的 CAST_START 载荷，照官方渲染层
    /// <c>MobileScreenMirroring.vue</c> 的 CAST_START 载荷抄：
    /// <c>{action, cast_source, castType:2, castMode:0, componentName, application_name, mirage_from:1}</c>。
    ///
    /// <para>[!!!] **本仓通路与官方不同**：官方是「渲染层 → 主进程 → 本地 HTTP
    /// <c>phoneCast.exe /start_mirror</c> → ODMF → 手机」。我们还没有出站 ODMF 控制面，
    /// 所以这里把同一份载荷用 <c>cast_ability_sync / phone_start_mirror</c> 这个
    /// **手机自己起投屏时用的 key** 推上 <c>Oplus_Cast</c>（该 handler 确定存在）。
    /// 手机是否认这个组合**尚未真机验证** —— 首次点应用投屏时按日志判断；
    /// 不认的表现是「手机端零反应」，届时再换 <c>msg_cmd</c>（候选见
    /// <c>docs\投屏-应用投屏官方实现-2026-11-22.md</c> 的未确证清单）。</para>
    ///
    /// <para>关闭用同一份载荷 + <c>action:"close"</code>（官方 <c>{castType:2, action:'close', componentName}</code>）。</para>
    /// </summary>
    /// <param name="componentName">手机应用组件名，如 <c>com.tencent.mm/.ui.LauncherUI</c>（就是列表项的 Id）。</param>
    /// <param name="appName">应用显示名（只给手机做标题/日志用，可为空）。</param>
    /// <param name="start">true = 起投；false = 停投。</param>
    public static string BuildAppCastPayload(string componentName, string appName, bool start)
    {
        var body = "{\"action\":\"" + (start ? "start" : "close") + "\","
                   + "\"application_name\":\"" + EscapeJsonString(appName ?? string.Empty) + "\","
                   + "\"castMode\":0,"
                   + "\"castType\":2,"
                   + "\"componentName\":\"" + EscapeJsonString(componentName ?? string.Empty) + "\","
                   + "\"mirage_from\":1}";
        return BuildCastAbilitySyncPayload("phone_start_mirror", body);
    }

    /// <summary>
    /// [!!] `Oplus_Cast` 上的 <c>process_cast_conflict</c> —— **让手机真正销毁投屏场景**。
    ///
    /// <para>手机端唯一会被它驱动的动作（`CastSceneManager.handleReceiveData` 的
    /// <c>case "process_cast_conflict"</c> → `handleProcessConflict(value)`）：
    /// <code>
    /// stopAllMirror();                       // → CastFactory.getCastInstance(1).stopMirror()
    /// if (conflictCodeTV == 111 || 210) 异步继续投屏; else sendContinueCast(component);
    /// </code>
    /// 这是**唯一**从 PC 侧能触发的 `stopAllMirror()` ——
    /// <c>screen_cast_disconnect</c> 只走 <c>handleCastDisconnectEvent</c>（置标志 + 停音频，
    /// **不 stopMirror**），所以手机才会在「投屏中 / 等 key」里挂着不走。</para>
    ///
    /// <para>[!] 用它的场景只有一个：**我们已经决定这一轮不投屏**（拒绝回放、或投屏收尾），
    /// 但手机还停在「投屏中 + 每 10s 一条 913B 等 key」的中间态。这个中间态下用户再点投屏，
    /// 手机 UI 认为「已在投屏」⇒ **一个字节都不发**（13:49:13 / 12:32:12.680 两次实证：
    /// 用户手动点投屏，PC 侧零新帧）。必须先把它打回空闲，点击才会重新产生 2.4~2.9KB 的
    /// <c>phone_start_mirror</c>（13:28:19 = 2581B、13:49:46 = 2407B 两次实证）。
    /// **正在投屏时绝不能发**（会掐掉用户那场）。</para>
    ///
    /// <para>body 字段名照 `CastSceneManager.CastSync` 的 <c>@SerializedName</c> 抄：
    /// <c>device_type</c> / <c>castComponent</c>（`handleProcessConflict` 只读这两个）。</para>
    /// </summary>
    public static string BuildProcessConflictPayload()
        => BuildCastAbilitySyncPayload("process_cast_conflict",
            "{\"castComponent\":\"\",\"device_type\":\"Win\"}");

    // ───────────────────────── 音频输出路径（pc_vdc_audio_event）─────────────────────────
    //
    // [!] 「PC 没声音」的**协议根因**就在这里，不是解码（2026-11-06 15:3x 定案）。
    //
    //   手机侧 `CastSceneManager.handleReceiveData` 有独立一分支：
    //     case "pc_vdc_audio_event": switchAudio(value)
    //   `switchAudio` 只认下面三个 body，各对应一次 `HeyCastSdkWrapper.setParameters(
    //   CastParamsInfo{ audioOutputPath=X, type=101 })`：
    //     "pc_audio_output"    -> 0   （PC 出声）
    //     "phone_audio_output" -> 1   （手机出声）
    //     "both_audio_output"  -> 2   （两端都出声）
    //
    //   而开镜那一刻 `CastSceneManager:1056` 用的是**手机本地缓存**
    //   `CastDeviceUtils.getAudioOutputPath()`（初值 0），把这个值交给 SDK。
    //   我们此前**从未发过**这条消息，SDK 也就从未被 setParameters 换过音频路径。
    //
    //   实测（15:31:22 offer / 15:31:23 answer）：我们 offer 的音频段是 a=recvonly，
    //   手机 answer 回的是 **a=inactive** —— 它明确声明「我不发音频」。
    //   ⇒ 不是我们解不出，是手机压根没打算发。
    public const string AudioEventCmd = "pc_vdc_audio_event";

    /// <summary>PC 出声（<c>audioOutputPath=0</c>）。</summary>
    public const string AudioOutputPc = "pc_audio_output";

    /// <summary>手机出声（<c>audioOutputPath=1</c>）。</summary>
    public const string AudioOutputPhone = "phone_audio_output";

    /// <summary>两端同时出声（<c>audioOutputPath=2</c>）。</summary>
    public const string AudioOutputBoth = "both_audio_output";

    /// <summary>
    /// 让手机把声音改送到 PC（投屏时 PC 才有声音）。
    /// 手机收到后 <c>switchAudio("pc_audio_output")</c> → <c>setParameters(type=101, audioOutputPath=0)</c>。
    /// </summary>
    public static string BuildAudioOutputToPcPayload()
        => BuildCastAbilitySyncPayload(AudioEventCmd, AudioOutputPc);

    /// <summary>
    /// DBR <c>mt=0x51</c> 的 data_sync 心跳（官方每 ~5s 一条）。手机靠它判定 DataBus 会话存活；
    /// 不发的话大约 20s 后手机主动断开（实测 20:36:07 / 20:35:07 两轮都在 ~23s 断）。
    /// </summary>
    public static string BuildHeartbeatJson(int module = 16005)
    {
        return "{\"data_sync_msg_encrypt\":false,\"data_sync_msg_id\":\"\","
             + "\"data_sync_msg_module\":" + module + ","
             + "\"data_sync_msg_payload\":\"{\\\"type\\\":\\\"heartbeat\\\",\\\"timestamp\\\":\\\"ping\\\"}\","
             + "\"data_sync_msg_priority\":-1,\"data_sync_msg_type\":\"heart_data_query\"}";
    }

    /// <summary>
    /// 从一段**上行明文**里抠出手机发来的剪贴板文本 —— 「手机 → PC」唯一的落地入口。
    ///
    /// <para>手机侧链路（<c>opsynergy</c> classes4）：剪贴板变化 →
    /// <c>ClipBoardDataBusScene</c> → DBS 消息 <c>key="clipboard_data"</c>，而 <c>value</c>
    /// 是**再转义一层**的 JSON 字符串（<c>ClipboardBean</c>）：
    /// <c>{"crossdeviceClipboardVersion":"1000","source":"pad|phone",
    /// "data":{"text":{"content":"…","encoding":"UTF-8"}}}</c>。
    /// 所以要解两层：外层 DBS 包装 → <c>value</c> 字符串 → 内层 bean → <c>data.text.content</c>。</para>
    ///
    /// <para>[!!] 只对**明文**帧有效。手机 DBS 体默认是 <c>payloadKind=0x04</c> 的 GCM 密文
    /// （见 <c>OnetChannel.IsEncryptedDbsUplink</c>），钥匙没命中时这里根本不会被调用。</para>
    /// </summary>
    public static bool TryExtractClipboardText(string raw, out string text)
    {
        text = string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        var marker = raw.IndexOf("\"clipboard_data\"", StringComparison.Ordinal);
        if (marker < 0)
        {
            marker = raw.IndexOf("clipboard_data", StringComparison.Ordinal);
        }

        if (marker < 0)
        {
            return false;
        }

        // [!!!] 和通知帧同样的坑：明文前面有 58B 二进制头，头部任意字节都可能恰好是 '{'。
        //   旧实现 `raw.IndexOf('{')` 会从乱码里的 '{' 开始，后面三层 JSON 全都解析失败，
        //   于是「帧收到了、解密了、剪贴板没反应」。统一用 TrimToJsonObject 的候选扫描，
        //   它会跳过不合法候选，直到找到真正能 JsonDocument.Parse 的外层对象。
        var outerJson = TrimToJsonObject(raw);
        if (outerJson is not null && TryClipboardFromJson(outerJson, out text, 0))
        {
            return true;
        }

        // 整条消息若被再转义一层，先反一层 `\"` → `"` 再解。
        if (raw.IndexOf("\\\"", StringComparison.Ordinal) >= 0)
        {
            var flat = raw.Replace("\\\"", "\"");
            var flatJson = TrimToJsonObject(flat);
            if (flatJson is not null && TryClipboardFromJson(flatJson, out text, 0))
            {
                return true;
            }

            return TryExtractContentFallback(flatJson ?? flat, out text);
        }

        // 兜底：外层 JSON 被 DBR 头破坏或截断，直接在原文里找 content 字段。
        return outerJson is not null && TryExtractContentFallback(outerJson, out text);
    }

    /// <summary>
    /// 逐层往下解 DBS 剪贴板消息：<c>key/value</c> → <c>dbs_msg_payload</c> → bean(<c>data.text.content</c>)。
    /// 每层都是「字符串里还套一段 JSON」，所以固定递归 3～4 层；层数上限 5 防炸。
    /// </summary>
    private static bool TryClipboardFromJson(string json, out string text, int depth)
    {
        text = string.Empty;
        if (depth > 5)
        {
            return false;
        }

        var end = FindJsonObjectEnd(json);
        if (end < 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json[..(end + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("key", out var key)
                && key.ValueKind == JsonValueKind.String
                && string.Equals(key.GetString(), "clipboard_data", StringComparison.Ordinal)
                && root.TryGetProperty("value", out var value))
            {
                var inner = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
                if (!string.IsNullOrEmpty(inner))
                {
                    if (TryReadContentFromJson(inner, out text))
                    {
                        return true;
                    }

                    if (TryClipboardFromJson(inner, out text, depth + 1))
                    {
                        return true;
                    }
                }
            }

            if (root.TryGetProperty("dbs_msg_payload", out var payload))
            {
                var inner = payload.ValueKind == JsonValueKind.String ? payload.GetString() : payload.GetRawText();
                if (!string.IsNullOrEmpty(inner) && TryClipboardFromJson(inner, out text, depth + 1))
                {
                    return true;
                }
            }

            // 已经落到 bean 本体：{crossdeviceClipboardVersion, source, data:{text:{content}}}
            return TryReadContent(root, out text);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadContentFromJson(string json, out string text)
    {
        text = string.Empty;
        var end = FindJsonObjectEnd(json);
        if (end < 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json[..(end + 1)]);
            return TryReadContent(doc.RootElement, out text);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 从 <paramref name="start"/> 处的 <c>{</c> 找到**同层配对**的 <c>}</c>（跳过字符串与转义）。
    /// 明文前面带二进制、后面可能带尾巴，不能用 <c>LastIndexOf('}')</c>。
    /// </summary>
    private static int FindJsonObjectEnd(string json)
    {
        var start = json.IndexOf('{');
        if (start < 0)
        {
            return -1;
        }

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < json.Length; i++)
        {
            var ch = json[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (ch)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }

                    break;
            }
        }

        return -1;
    }

    private static bool TryReadContent(JsonElement root, out string text)
    {
        text = string.Empty;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!data.TryGetProperty("text", out var textNode) || textNode.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!textNode.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        text = content.GetString() ?? string.Empty;
        return text.Length > 0;
    }

    private static bool TryExtractContentFallback(string raw, out string text)
    {
        text = string.Empty;
        const string needle = "\"content\":\"";
        var at = raw.IndexOf(needle, StringComparison.Ordinal);
        if (at < 0)
        {
            return false;
        }

        var i = at + needle.Length;
        var sb = new StringBuilder();
        while (i < raw.Length)
        {
            var ch = raw[i];
            if (ch == '\\' && i + 1 < raw.Length)
            {
                var esc = raw[i + 1];
                switch (esc)
                {
                    case 'n': sb.Append('\n'); i += 2; continue;
                    case 'r': sb.Append('\r'); i += 2; continue;
                    case 't': sb.Append('\t'); i += 2; continue;
                    case '"': sb.Append('"'); i += 2; continue;
                    case '\\': sb.Append('\\'); i += 2; continue;
                    case 'u' when i + 5 < raw.Length:
                        if (ushort.TryParse(raw.AsSpan(i + 2, 4), NumberStyles.HexNumber,
                                CultureInfo.InvariantCulture, out var code))
                        {
                            sb.Append((char)code);
                            i += 6;
                            continue;
                        }

                        break;
                }

                sb.Append(ch);
                i++;
                continue;
            }

            if (ch == '"')
            {
                break;
            }

            sb.Append(ch);
            i++;
        }

        text = sb.ToString();
        return text.Length > 0;
    }

    /// <summary>拓扑 hello（msgType=0x03）：把本机作为 DBR 邻居通告给手机。字段名逐字节对照抓包（注意大写的 L）。</summary>
    public static string BuildTopologyHelloJson(string deviceIdHexUpper, string deviceName)
    {
        return "{\n"
             + "\t\"mPayLoad\":\t{\n"
             + "\t\t\"mDeviceIdBondMap\":\t{\n"
             + "\t\t\t\"1\":\t\"" + deviceIdHexUpper + "\"\n"
             + "\t\t},\n"
             + "\t\t\"mDeviceName\":\t\"" + deviceName + "\",\n"
             + "\t\t\"mLinkCost\":\t2,\n"
             + "\t\t\"mLinkType\":\t16,\n"
             + "\t\t\"mMprMode\":\t0,\n"
             + "\t\t\"mOnetId\":\t\"" + deviceIdHexUpper + "\",\n"
             + "\t\t\"mProtocol\":\t1\n"
             + "\t},\n"
             + "\t\"mPayLoadType\":\t1\n"
             + "}";
    }

    /// <summary>
    /// 构造一条 DBS 消息的 **AF body**（不含 2 字节 AF 头与长度前缀）：
    /// <c>[0x00][61B DBR 头][DBS JSON]</c>。外层由 <see cref="OnetChannel"/> 用
    /// <c>sessionId=853</c> 的 AF 头包起来，正好还原抓包里的 <c>0d 54 00 …</c>。
    /// </summary>
    public static byte[] BuildAfBody(
        byte[] localDeviceId,
        byte[] peerDeviceId,
        ulong sequence,
        byte messageType,
        string json)
    {
        if (localDeviceId.Length != 6)
        {
            throw new ArgumentException("localDeviceId 必须是 6 字节", nameof(localDeviceId));
        }

        if (peerDeviceId.Length != 6)
        {
            throw new ArgumentException("peerDeviceId 必须是 6 字节", nameof(peerDeviceId));
        }

        var payload = Encoding.UTF8.GetBytes(json);
        var buffer = new List<byte>(payload.Length + 80);

        buffer.Add(DataBusChannel);
        buffer.AddRange(localDeviceId);
        WriteUInt64BigEndian(buffer, sequence);
        buffer.AddRange(localDeviceId);
        buffer.AddRange(peerDeviceId);
        buffer.Add(messageType);
        buffer.Add(5);
        buffer.Add(0);
        buffer.Add(0);
        buffer.Add(0xFF);
        buffer.AddRange(new byte[] { 0x00, 0x00, 0x00, 0xFF });
        buffer.AddRange(new byte[] { 0x00, 0x00, 0x00, 0xFF });
        buffer.AddRange(new byte[] { 0x00, 0x00, 0x00, 0xFF });
        buffer.Add(1);
        WriteUInt32BigEndian(buffer, 1);
        buffer.AddRange(peerDeviceId);
        WriteUInt32BigEndian(buffer, 0);
        buffer.AddRange(payload);

        return buffer.ToArray();
    }

    /// <summary>
    /// ONET 帧的「JSON API 通道」号：官方 PC 端与手机之间的 <c>file.*</c> / <c>app.*</c>
    /// 全部走这条通道，**不是** DBS topic，也不是 WSS。
    ///
    /// <para>取证：官方抓包（VLAN 帧，跳 4B 再解 IPv4）
    /// 里 <c>192.168.1.20:46999 → 192.168.1.10:37197</c> 的帧体形如
    /// <c>00 5a | 01 9c | 00 | {"api":"init.capability.sync",…}</c>：
    /// 2B 总长（含 cmd 与 flag）、2B 通道号 0x019C、1B payloadKind、明文 JSON。</para>
    /// </summary>
    public const ushort FileApiChannel = 0x019C;

    /// <summary>请求帧的 payloadKind：<c>0x00</c> = 明文 JSON（官方 PC 端全部如此）。</summary>
    public const byte FileApiPlainKind = 0x00;

    /// <summary>
    /// 组一条文件 API 请求的 JSON 文本。
    /// 官方形状（抓包 逐字）：
    /// <c>{"api":"file.category.query","deviceId":"A1B2C3D4E5F6","header":{"clientVersion":"1.0.0","apilevel":"1"},"body":{…},"sessionId":"&lt;uuid&gt;"}</c>。
    /// <c>init.capability.sync</c> 是特例：只有 <c>api</c> 与 <c>body</c>，没有 header/deviceId/sessionId。
    /// </summary>
    public static string BuildFileApiJson(
        string api, string? deviceId, string? sessionId, string? bodyJson, bool includeHeader = true,
        bool includeDeviceId = true)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append("{\"api\":\"").Append(api).Append('"');

        if (includeDeviceId && !string.IsNullOrEmpty(deviceId))
        {
            sb.Append(",\"deviceId\":\"").Append(deviceId).Append('"');
        }

        if (includeHeader)
        {
            // [!!] 必须是 "1.0.0"，不是 MacClientVersion 那个 16.2.20：抓包 里 file.* 的 header
            //   逐字是 {"clientVersion":"1.0.0","apilevel":"1"}，塞 16.2.20 有可能被手机当新版本拒绝。
            sb.Append(",\"header\":{\"clientVersion\":\"1.0.0\",\"apilevel\":\"1\"}");
        }

        if (!string.IsNullOrEmpty(bodyJson))
        {
            sb.Append(",\"body\":").Append(bodyJson);
        }

        if (!string.IsNullOrEmpty(sessionId))
        {
            sb.Append(",\"sessionId\":\"").Append(sessionId).Append('"');
        }

        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// 把一条 JSON API 请求包成 ONET 帧：<c>[2B 总长][2B 0x019C][1B 0x00][JSON]</c>。
    /// 总长按 抓包 实测是「cmd + flag + JSON」，**不含**自身这 2 字节。
    /// </summary>
    public static byte[] FrameFileApiRequest(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var total = 2 + 1 + body.Length;           // cmd(2) + payloadKind(1) + JSON
        var frame = new byte[2 + total];

        frame[0] = (byte)(total >> 8);
        frame[1] = (byte)total;

        // [!!] 不能写 `(byte)FileApiChannel`：0x019C=412 是**编译期常量**，窄化转换直接 CS0221
        //   （即使加了 (byte) 也报错）。取低 8 位才是合法写法。
        frame[2] = (byte)(FileApiChannel >> 8);
        frame[3] = (byte)(FileApiChannel & 0xFF);
        frame[4] = FileApiPlainKind;
        body.CopyTo(frame, 5);

        return frame;
    }

    /// <summary>按 `[u16 BE len]` 给 OAFP 帧加上长度前缀。</summary>
    public static byte[] Frame(byte[] payload)
    {
        var frame = new byte[2 + payload.Length];
        frame[0] = (byte)(payload.Length >> 8);
        frame[1] = (byte)payload.Length;
        payload.CopyTo(frame, 2);
        return frame;
    }

    /// <summary>12 位 hex PDID -> 6 字节。</summary>
    public static byte[] ParseDeviceId(string hex)
    {
        if (hex.Length != 12)
        {
            throw new ArgumentException("PDID 必须是 12 位 hex", nameof(hex));
        }

        return Convert.FromHexString(hex);
    }

    private static void WriteUInt64BigEndian(List<byte> buffer, ulong value)
    {
        for (var shift = 56; shift >= 0; shift -= 8)
        {
            buffer.Add((byte)(value >> shift));
        }
    }

    private static void WriteUInt32BigEndian(List<byte> buffer, uint value)
    {
        buffer.Add((byte)(value >> 24));
        buffer.Add((byte)(value >> 16));
        buffer.Add((byte)(value >> 8));
        buffer.Add((byte)value);
    }

    private static string EscapeJsonString(string value)
    {
        var sb = new StringBuilder(value.Length + 16);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    // 其余控制字符按 JSON 规范转成 \u00XX —— 剪贴板里偶尔有 \u0000/\u001B
                    // （从终端/富文本复制），直接原样塞进去手机会 parse 失败且没有任何日志。
                    if (c < 0x20)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4"));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.ToString();
    }

    // ── 通知同步（手机 → PC）────────────────────────────────────────────────
    //
    // 官方抓包里写死的一对 topic：
    //   PC 发布 → Oplus_HeySynergy_PcConnect_SyncNotification_Subscriber
    //   PC 订阅 → Oplus_HeySynergy_PcConnect_SyncNotification_Publisher（手机往这里推通知）
    // 载荷形状：{"key":"HeySynergy_Notification_Add","value":"<被再转义一层的 JSON>"}
    //          {"key":"HeySynergy_Notification_Delete","value":"<要撤掉的那条的 id>"}
    //          {"key":"HeySynergy_Notification_Error","value":""}
    // 官方自己也往 Subscriber 发 Add 且 value 为空 —— 那是「PC 侧已就绪」的握手，不是一条通知。

    public const string SyncNotificationPublisherTopic = "Oplus_HeySynergy_PcConnect_SyncNotification_Publisher";
    public const string SyncNotificationSubscriberTopic = "Oplus_HeySynergy_PcConnect_SyncNotification_Subscriber";
    public const string NotificationAddKey = "HeySynergy_Notification_Add";
    public const string NotificationDeleteKey = "HeySynergy_Notification_Delete";
    public const string NotificationErrorKey = "HeySynergy_Notification_Error";

    /// <summary>
    /// 从解出来的 DBS 明文里抽一条手机通知。
    /// <paramref name="removedKey"/> 非空表示这是一条 Delete（要撤掉哪条）。
    /// </summary>
    public static bool TryParsePhoneNotification(string raw, out NotificationItem? item, out string? removedKey)
    {
        item = null;
        removedKey = null;
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        // [!!!] 2026-11-20 21:50 —— 手工「一层层剥转义」在真机上不可行：
        //   外层 `dbs_msg_payload` 是一个 JSON 字符串，里面的 `\"` 属于**内层 JSON 的语法**，
        //   一旦无条件替换成 `"`，内层结构当场散架（21:45 那轮四条全灭就是这么来的）。
        //   正确姿势是**用 JSON 解析器逐层取值**：每层都交给 JsonDocument，让它替我们解转义。
        var outerJson = TrimToJsonObject(raw);
        var payload = outerJson is null ? null : GetJsonString(outerJson, "dbs_msg_payload");
        var body = payload ?? raw;

        var addAt = body.IndexOf(NotificationAddKey, StringComparison.Ordinal);
        var delAt = body.IndexOf(NotificationDeleteKey, StringComparison.Ordinal);
        if (addAt < 0 && delAt < 0)
        {
            var bodyJson = TrimToJsonObject(body);
            addAt = bodyJson?.IndexOf(NotificationAddKey, StringComparison.Ordinal) ?? -1;
            delAt = bodyJson?.IndexOf(NotificationDeleteKey, StringComparison.Ordinal) ?? -1;
            if (addAt < 0 && delAt < 0)
            {
                return false;
            }

            body = bodyJson!;
        }

        var value = GetJsonString(body, "value");
        if (value is null)
        {
            // body 不是合法 JSON（比如带二进制头）：退回手工抽一次
            value = ExtractStringField(body, Math.Max(addAt, delAt), "value");
        }

        if (addAt < 0)
        {
            // Delete 的 value 就是一个纯 id 字符串（真机：0|com.android.shell|2020|miscellaneous|2000）
            removedKey = value ?? string.Empty;
            return true;
        }

        // value 为空 = 官方那条「PC 就绪」握手（或者手机的保活），都不上屏。
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        // value 是通知对象（可能还带一层转义）：能当 JSON 解就按字段取，
        // 解不了就退到 ScanRawField 按名字扫（真机上这两种都出现过）。
        var valueJson = TrimToJsonObject(value!);
        if (valueJson is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(valueJson);
                item = BuildNotificationItem(doc.RootElement);
                if (item is not null)
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                var unescaped = TrimToJsonObject(value!.Replace("\\\"", "\""));
                if (unescaped is not null)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(unescaped);
                        item = BuildNotificationItem(doc.RootElement);
                        if (item is not null)
                        {
                            return true;
                        }
                    }
                    catch (JsonException)
                    {
                        // 落到下面的字段扫描
                    }
                }
            }
        }

        var scanTitle = ScanRawField(value!, "contractedTitle")
                        ?? ScanRawField(value!, "expandedTitle")
                        ?? ScanRawField(value!, "title");
        var scanBody = ScanRawField(value!, "contractedContent")
                       ?? ScanRawField(value!, "expandedContent")
                       ?? ScanRawField(value!, "content")
                       ?? ScanRawField(value!, "text");
        var scanApp = ScanRawField(value!, "appName") ?? ScanRawField(value!, "packageName") ?? ScanRawField(value!, "package");

        if (string.IsNullOrWhiteSpace(scanTitle) && string.IsNullOrWhiteSpace(scanBody) && string.IsNullOrWhiteSpace(scanApp))
        {
            item = null;
            return false;
        }

        item = new NotificationItem
        {
            Title = scanTitle ?? string.Empty,
            Text = scanBody ?? string.Empty,
            AppName = scanApp ?? string.Empty,
            PackageName = ScanRawField(value!, "packageName") ?? string.Empty,
        };

        var scanId = ScanRawField(value!, "notificationKey") ?? ScanRawField(value!, "notificationId");
        if (!string.IsNullOrWhiteSpace(scanId))
        {
            item.Id = scanId!;
            item.SourceKey = scanId;
        }

        return true;
    }

    /// <summary>
    /// 手机推「应用白名单」列表用的 DBS key —— **应用投屏的素材来源**。
    ///
    /// <para>官方 PC 端（官方客户端包，<c>src/main/...</c> 的 key 表）里：
    /// <c>PHONE_APP:'all_white_app'</c>、<c>RECENT_APP:'all_recent_app'</c>、
    /// <c>INSTALL_APP:'install_app'</c>、<c>UNINSTALL_APP:'uninstall_app'</c>。
    /// 前端拿到 <c>data.all_white_app</c> 之后是**再 JSON.parse 一次**才成数组的
    /// （`convertJsonToArray(phoneApp.data.all_white_app)`）。见
    /// <c>docs\投屏-应用投屏官方实现-2026-11-22.md</c>。</para>
    /// </summary>
    public const string PhoneAppListKey = "all_white_app";

    /// <summary>手机推「最近使用」应用（只是 id 列表，按 <see cref="PhoneAppListKey"/> 映射成项）。</summary>
    public const string PhoneRecentAppKey = "all_recent_app";

    /// <summary>
    /// 从解出来的 DBS 明文里抽「手机应用列表」（<see cref="PhoneAppListKey"/>）。
    ///
    /// <para>形态兼容三种：① <c>{"key":"all_white_app","value":"[{...}]"}</c>；
    /// ② <c>dbs_msg_payload</c> 里再套一层；③ 直接就是数组。取不到 value 就在 key 之后
    /// 找第一个 JSON 数组硬切（真机上「半包/带二进制头」时走到这条）。</para>
    /// </summary>
    public static bool TryParsePhoneAppList(string raw, out List<PhoneAppItem> apps)
    {
        apps = new List<PhoneAppItem>();
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        var at = raw.IndexOf(PhoneAppListKey, StringComparison.Ordinal);
        if (at < 0)
        {
            return false;
        }

        var value = ExtractStringField(raw, at, "value");

        var arrAt = raw.IndexOf('[', at);
        var rawArray = arrAt >= 0 ? TrimToJsonArray(raw[arrAt..]) : null;

        foreach (var candidate in new[] { value, rawArray, raw })
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var parsed = ParseAppArray(candidate!);
            if (parsed.Count == 0)
            {
                // value 里的数组常常还是「再转义一层」的字符串：把 \" 还原成 " 再来一次。
                parsed = ParseAppArray(candidate!.Replace("\\\"", "\""));
            }

            if (parsed.Count > 0)
            {
                apps = parsed;
                return true;
            }
        }

        return false;
    }

    /// <summary>把一个 JSON 数组文本解析成应用项（<c>id</c> / <c>name</c> / 图标）。</summary>
    private static List<PhoneAppItem> ParseAppArray(string text)
    {
        var result = new List<PhoneAppItem>();
        var json = TrimToJsonArray(text) ?? text;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    var only = el.GetString();
                    if (!string.IsNullOrWhiteSpace(only))
                    {
                        result.Add(new PhoneAppItem
                        {
                            Id = only!,
                            Name = only!,
                            Package = PackageOfComponent(only!),
                        });
                    }

                    continue;
                }

                if (el.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = JsonText(el, "id")
                         ?? JsonText(el, "componentName")
                         ?? JsonText(el, "component_name")
                         ?? JsonText(el, "packageName")
                         ?? JsonText(el, "package");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var name = JsonText(el, "name")
                           ?? JsonText(el, "appName")
                           ?? JsonText(el, "label")
                           ?? JsonText(el, "displayName");

                result.Add(new PhoneAppItem
                {
                    Id = id!,
                    Name = string.IsNullOrWhiteSpace(name) ? id! : name!,
                    Package = PackageOfComponent(id!),
                    Icon = JsonText(el, "icon") ?? JsonText(el, "iconUrl") ?? JsonText(el, "iconData"),
                });
            }
        }
        catch (JsonException)
        {
            // 不是合法 JSON：退回空列表，由调用方决定要不要把原文打进日志。
        }

        return result;
    }

    private static string? JsonText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary><c>com.tencent.mm/.ui.LauncherUI</c> → <c>com.tencent.mm</c>；没有斜杠就原样。
    /// 真机上 HTTP 列表的键直接就是包名，DBS 那条是 <c>包名/Activity</c>，所以两边都要过这个。</summary>
    public static string PackageOfComponent(string component)
    {
        var slash = component.IndexOf('/');
        return slash > 0 ? component[..slash] : component;
    }

    /// <summary>把一个字符串里第一个 <c>[</c> 到配对的 <c>]</c> 截出来（跳过字符串里的方括号）。</summary>
    private static string? TrimToJsonArray(string text)
    {
        var start = text.IndexOf('[');
        if (start < 0)
        {
            return null;
        }

        var depth = 0;
        var inString = false;
        var escape = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (escape)
            {
                escape = false;
                continue;
            }

            if (inString)
            {
                if (c == '\\')
                {
                    escape = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }

            if (c == '[')
            {
                depth++;
            }
            else if (c == ']')
            {
                depth--;
                if (depth == 0)
                {
                    return text[start..(i + 1)];
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 从字符串里截出第一个**合法**的 JSON 对象（跳过字符串里的花括号）。
    ///
    /// <para>[!] 通知帧明文前面带 58B 二进制头，头部任意字节都可能是 <c>0x7B</c>（'{'）或
    /// <c>0x7D</c>（'}'）。旧实现只看第一个 <c>{</c>：一旦二进制头里出现 '{'，就会从乱码开始
    /// 截取，配不平或截出非法 JSON，最终把整条通知判成「没解出条目」。这里改为逐个尝试候选
    /// <c>{</c>，并且用 <see cref="JsonDocument"/> 校验，直到找到真正的 JSON 对象。</para>
    /// </summary>
    private static string? TrimToJsonObject(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var search = 0;
        while (search < text.Length)
        {
            var start = text.IndexOf('{', search);
            if (start < 0)
            {
                return null;
            }

            var end = FindJsonObjectEnd(text, start);
            if (end > start)
            {
                var candidate = text[start..(end + 1)];
                try
                {
                    using var doc = JsonDocument.Parse(candidate);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        return candidate;
                    }
                }
                catch (JsonException)
                {
                    // 二进制头里的 '{' 配出来的伪对象，继续往后找真正的 JSON 起点。
                }
            }

            search = start + 1;
        }

        return null;
    }

    /// <summary>从 <paramref name="start"/> 的 <c>{</c> 起找配对的 <c>}</c>，返回其下标；找不到返回 -1。</summary>
    private static int FindJsonObjectEnd(string text, int start)
    {
        var depth = 0;
        var inString = false;
        var escape = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (escape)
            {
                escape = false;
                continue;
            }

            if (inString)
            {
                if (c == '\\')
                {
                    escape = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }

                    break;
            }
        }

        return -1;
    }

    /// <summary>在一个合法 JSON 对象里取字符串字段（大小写不敏感）；不是字符串/取不到返回 null。</summary>
    private static string? GetJsonString(string json, string field)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, field, StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind is JsonValueKind.String)
                {
                    return property.Value.GetString();
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    /// <summary>
    /// 在原始文本里按名字扫一个字符串字段，**不管转义层数**。
    /// 真机形态：<c>\"contractedTitle\":\"凛冬将至\"</c>，也有 <c>"title":"x"</c>。
    /// 关键难点是「结束引号」和「值里的转义引号」长得一样，用「后面紧跟 , } : 或反斜杠」来区分。
    /// </summary>
    private static string? ScanRawField(string raw, string name)
    {
        var from = 0;
        while (true)
        {
            var idx = raw.IndexOf(name, from, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return null;
            }

            from = idx + name.Length;

            var i = from;
            while (i < raw.Length && (raw[i] == '\\' || raw[i] == '"'))
            {
                i++;
            }

            while (i < raw.Length && char.IsWhiteSpace(raw[i]))
            {
                i++;
            }

            if (i >= raw.Length || raw[i] != ':')
            {
                continue;
            }

            i++;
            while (i < raw.Length && char.IsWhiteSpace(raw[i]))
            {
                i++;
            }

            while (i < raw.Length && (raw[i] == '\\' || raw[i] == '"'))
            {
                i++;   // 跳过开引号（可能带反斜杠）
            }

            var sb = new StringBuilder();
            while (i < raw.Length)
            {
                var c = raw[i];

                if (c == '\\' && i + 1 < raw.Length)
                {
                    var next = raw[i + 1];
                    if (next is '"' or '\\')
                    {
                        var after = i + 2 < raw.Length ? raw[i + 2] : '\0';
                        // `\"` 后面紧跟 分隔符 ⇒ 这是值的结束引号，不是内容里的引号
                        if (after is ',' or '}' or ']' or ':' or '\\' or '\0')
                        {
                            break;
                        }

                        sb.Append(next);
                        i += 2;
                        continue;
                    }

                    sb.Append(c);
                    i++;
                    continue;
                }

                if (c == '"')
                {
                    break;
                }

                sb.Append(c);
                i++;
            }

            var value = sb.ToString().Trim();
            if (value.Length > 0)
            {
                return value;
            }
        }
    }

    /// <summary>官方 PC 就绪握手：<c>{"key":"HeySynergy_Notification_Add","value":""}</c>。</summary>
    public static string BuildNotificationReadyPayload()
        => "{\"key\":\"" + NotificationAddKey + "\",\"value\":\"\"}";

    /// <summary>
    /// 官方 PC 的**三条**注册（倒推自官方 Windows 端脚本：
    /// <c>registerNotificationAdd / registerNotificationDelete / registerNotificationError</c>，
    /// 三条都是 <c>{"key":…,"value":""}</c>，发往 …SyncNotification_Subscriber）。
    /// 我们之前只发了 Add 一条 —— 很可能就是手机一直重推整份快照、不再报新消息的原因。
    /// </summary>
    public static IEnumerable<(string Topic, string Payload)> BuildNotificationRegistrations()
    {
        var topic = SyncNotificationSubscriberTopic;
        yield return (topic, BuildNotificationReadyPayload());
        yield return (topic, "{\"key\":\"" + NotificationDeleteKey + "\",\"value\":\"\"}");
        yield return (topic, "{\"key\":\"" + NotificationErrorKey + "\",\"value\":\"\"}");
    }

    private static NotificationItem? BuildNotificationItem(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var item = new NotificationItem
        {
            // 真机结构（21:31 QQ 那条 8230B 的 Add）：
            //   {"contractedChild":{"contractedContent":"","contractedTitle":"","largeIconByteStr":"","progress":{…}},
            //    "expandedChild":{…}, …}
            // 标题/正文都在 contractedChild / expandedChild 里面，根上没有 title/text。
            Title = FirstString(root, "title", "notificationTitle", "subject", "name")
                    ?? FirstStringInChild(root, "contractedChild", "contractedTitle", "title")
                    ?? FirstStringInChild(root, "expandedChild", "expandedTitle", "title")
                    ?? string.Empty,
            Text = FirstString(root, "text", "content", "message", "body", "summary", "description")
                   ?? FirstStringInChild(root, "contractedChild", "contractedContent", "content", "text")
                   ?? FirstStringInChild(root, "expandedChild", "expandedContent", "content", "text")
                   ?? string.Empty,
            AppName = FirstString(root, "appName", "app_name", "applicationName", "appLabel", "label") ?? string.Empty,
            PackageName = FirstString(root, "packageName", "package_name", "package", "pkg", "pkgName") ?? string.Empty,
        };

        var idField = FirstString(root, "notificationKey", "id", "notificationId", "noticeId", "key", "uuid", "tag");
        if (!string.IsNullOrWhiteSpace(idField))
        {
            item.Id = idField!;
            item.SourceKey = idField;
        }

        // [!] 2026-12-10：手机帧里真正带的是 `whenTime`（毫秒 epoch，和 pkgName/importanceLevel 同一层，
        //   实测 15:12 快照里 24 条全有）。原来没认这个键 ⇒ PostedAt 一律等于「到达时刻」，
        //   通知列表里所有存量通知都显示成「刚连上的那一刻」，也分不清哪些是连接之前就有的。
        var timeText = FirstString(root, "whenTime", "postTime", "time", "timestamp", "when", "date", "notifyTime");
        if (!string.IsNullOrWhiteSpace(timeText) && long.TryParse(timeText, out var epoch))
        {
            item.PostedAt = epoch > 1_000_000_000_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(epoch)
                : DateTimeOffset.FromUnixTimeSeconds(epoch);
        }

        // 应用图标：官方帧里就在 headerView.smallIconByteStr（105×105 PNG 的 base64，
        // 且 Android 的 Base64 默认按 76 字符插 '\n' —— 解码前必须先清空白）。
        // 这条真机实文（2026-11-20 22:09 得物那条 7164B）里 largeIconByteStr 是空串，
        // 只有 headerView.smallIconByteStr 有数据，所以优先它。
        item.IconBytes = ExtractIconBytes(root);

        // 应用名缺失时用包名兜底（比空白好认）。
        if (string.IsNullOrWhiteSpace(item.AppName) && !string.IsNullOrWhiteSpace(item.PackageName))
        {
            item.AppName = item.PackageName;
        }

        if (string.IsNullOrWhiteSpace(item.AppName)
            && string.IsNullOrWhiteSpace(item.Title)
            && string.IsNullOrWhiteSpace(item.Text))
        {
            return null;
        }

        return item;
    }

    private static string? FirstStringInChild(JsonElement root, string child, params string[] names)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, child, StringComparison.OrdinalIgnoreCase)
                || property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            return FirstString(property.Value, names);
        }

        return null;
    }

    /// <summary>
    /// 从通知体里取应用图标字节。抓包实证的位置：<c>headerView.smallIconByteStr</c>
    /// （105×105 PNG 的 base64，每 76 字符带一个 '\n'）。
    /// 兜底再找 <c>iconByteStr</c>（messagingStyle 的对话人头像）。
    /// </summary>
    private static byte[]? ExtractIconBytes(JsonElement root)
    {
        var raw = FirstStringInChild(root, "headerView", "smallIconByteStr")
                  ?? FindStringDeep(root, "smallIconByteStr", 4)
                  ?? FindStringDeep(root, "iconByteStr", 4);

        return DecodeBase64Png(raw);
    }

    private static string? FindStringDeep(JsonElement element, string name, int depth)
    {
        if (depth <= 0)
        {
            return null;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.String)
                    {
                        return property.Value.GetString();
                    }

                    var nested = FindStringDeep(property.Value, name, depth - 1);
                    if (!string.IsNullOrEmpty(nested))
                    {
                        return nested;
                    }
                }

                return null;

            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray())
                {
                    var nested = FindStringDeep(child, name, depth - 1);
                    if (!string.IsNullOrEmpty(nested))
                    {
                        return nested;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    /// <summary>base64 → PNG 字节。清空白、兼容 base64url 与 <c>data:</c> 前缀，非 PNG 一律返回 null。</summary>
    private static byte[]? DecodeBase64Png(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (!char.IsWhiteSpace(ch))
            {
                sb.Append(ch);
            }
        }

        var s = sb.ToString();

        var marker = s.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
        if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && marker > 0)
        {
            s = s[(marker + 7)..];
        }

        // base64url 变体（- _）；标准表的 + / 不受影响，替换是安全的。
        s = s.Replace('-', '+').Replace('_', '/');

        switch (s.Length % 4)
        {
            case 2:
                s += "==";
                break;
            case 3:
                s += "=";
                break;
            case 1:
                return null;   // 不可能的长度，直接放弃
        }

        try
        {
            var bytes = Convert.FromBase64String(s);
            // PNG 魔数 89 50 4E 47；其它格式（JPEG 等）也认，交给 UI 解码
            if (bytes.Length < 8)
            {
                return null;
            }

            var isPng = bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
            var isJpeg = bytes[0] == 0xFF && bytes[1] == 0xD8;
            return isPng || isJpeg ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? FirstString(JsonElement root, params string[] names)    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            foreach (var property in root.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                switch (property.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        return property.Value.GetString();
                    case JsonValueKind.Number:
                        return property.Value.GetRawText();
                    case JsonValueKind.Object:
                        // 有些字段是 { "content": "…" } 这种双层结构，再往下摘一层。
                        foreach (var inner in new[] { "content", "text", "value", "title" })
                        {
                            if (property.Value.TryGetProperty(inner, out var nested)
                                && nested.ValueKind == JsonValueKind.String)
                            {
                                return nested.GetString();
                            }
                        }

                        break;
                }
            }
        }

        return null;
    }

    /// <summary>从 <paramref name="from"/> 之后找第一个 <c>"name":"…"</c> 的字符串值（处理反斜杠转义）。</summary>
    private static string? ExtractStringField(string text, int from, string name)
    {
        var at = text.IndexOf("\"" + name + "\"", from, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var colon = text.IndexOf(':', at + name.Length + 2);
        if (colon < 0 || colon + 1 >= text.Length)
        {
            return null;
        }

        var i = colon + 1;
        while (i < text.Length && (text[i] == ' ' || text[i] == '\t' || text[i] == '\r' || text[i] == '\n'))
        {
            i++;
        }

        if (i >= text.Length || text[i] != '"')
        {
            return null;
        }

        i++;
        var sb = new StringBuilder();
        while (i < text.Length && text[i] != '"')
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                var next = text[i + 1];
                if (next == '"' || next == '\\')
                {
                    sb.Append(next);
                    i += 2;
                    continue;
                }
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }
}
