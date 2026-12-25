namespace OhMyHyperConnect.Devices;

internal static class NotificationAppNames
{
    internal static IReadOnlyDictionary<string, string> Presets { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["com.tencent.mm"] = "微信",
            ["com.tencent.mobileqq"] = "QQ",
            ["com.tencent.wework"] = "企业微信",
            ["com.alibaba.android.rimet"] = "钉钉",
            ["com.ss.android.lark"] = "飞书",
            ["com.android.incallui"] = "电话",
            ["com.android.mms"] = "短信",
            ["com.miui.mms"] = "小米短信",
            ["com.eg.android.AlipayGphone"] = "支付宝",
            ["com.sankuai.meituan"] = "美团",
            ["com.jingdong.app.mall"] = "京东",
            ["com.taobao.taobao"] = "淘宝",
            ["com.coolapk.market"] = "酷安",
            ["com.xingin.xhs"] = "小红书",
            ["tv.danmaku.bili"] = "哔哩哔哩"
        }.AsReadOnly();
}
