using System.Net.Http;

namespace PengchuanTray;

/// <summary>
/// 局域网 HTTP 客户端统一入口（2026-12-23，P0：开了系统代理就连不上电脑）。
///
/// HttpClient 默认按环境变量/系统代理设置走代理（HttpClient.DefaultProxy）。
/// 用户开着 127.0.0.1:7897 时，本机发往手机 192.168.x.x 的请求也被送进代理，
/// 超时后退回中继/云端，表现为「打开贴传连不上电脑」。HTTP_PROXY 的 NO_PROXY
/// 默认不含局域网网段，不能依赖环境变量，这里显式关闭代理。
///
/// 只供局域网直连（手机、LocalSend 对端）使用；云端/中继客户端不要套用，
/// 它们继续按系统代理设置访问公网。
/// </summary>
internal static class LanHttp
{
    /// <summary>新建不走任何代理的处理器；调用方可继续配置证书校验/客户端证书。</summary>
    public static HttpClientHandler CreateHandler() => new() { UseProxy = false };
}
