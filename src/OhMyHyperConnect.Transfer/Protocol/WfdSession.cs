// 参考 HyperClix 37d8b46 (MIT) crates/hyperclix-media/src/wfd/handlers.rs。
// Copyright (c) 2026 linglitel，许可见 LICENSE.hyperclix.txt。投屏和相机预览共用接收端会话。
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OhMyHyperConnect.Transfer.Protocol;

internal sealed class WfdSession(WfdRtsp rtsp, IPEndPoint peer, int rtpPort,
    Func<WfdRtp, CancellationToken, ValueTask> prepareMedia, string? cameraVideoFormats = null)
{
    private readonly Dictionary<uint, string> _pending = [];
    private string _url = $"rtsp://{peer}/wfd1.0/streamid=0";
    private uint _sequence;
    private string? _session;
    private bool _optionsSent;

    internal WfdRtp? Media { get; private set; }
    internal bool Playing { get; private set; }
    internal bool AwaitingSetup => Media is null && _pending.ContainsValue("SETUP");
    internal bool AwaitingPlay => !Playing && _pending.ContainsValue("PLAY");

    internal async Task<bool> HandleAsync(WfdRtspMessage message, CancellationToken token)
    {
        var start = message.StartLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (start.Length >= 2 && start[0] == "RTSP/1.0")
        {
            await HandleResponseAsync(message, start[1], token).ConfigureAwait(false);
            return true;
        }
        if (start.Length != 3 || start[2] != "RTSP/1.0")
            throw new InvalidDataException("投屏 RTSP 请求格式无效。");

        var method = start[0];
        if (method is "OPTIONS" or "GET_PARAMETER" or "SET_PARAMETER" or "TEARDOWN")
            MediaTrace.Log.Packet($"RTSP <- {method} seq={message.CSeq} body={message.Body.Length}");
        var header = message.Session is not null && _session is not null ? $"Session: {_session}" : null;
        var body = "";
        string? trigger = null;
        switch (method)
        {
            case "OPTIONS":
                header = "Public: org.wfa.wfd1.0, OPTIONS, GET_PARAMETER, SET_PARAMETER";
                break;
            case "GET_PARAMETER":
                body = Capabilities(message.Body);
                break;
            case "SET_PARAMETER":
                trigger = SetParameters(message.Body);
                break;
        }
        await rtsp.WriteAsync("RTSP/1.0 200 OK", message.CSeq, header, body, token).ConfigureAwait(false);
        MediaTrace.Log.Packet($"RTSP -> 200 seq={message.CSeq} body={body.Length}");

        if (method == "TEARDOWN")
        {
            _session = null;
            return false;
        }
        if (trigger == "TEARDOWN") return false;
        if (method == "OPTIONS" && !_optionsSent)
        {
            _optionsSent = true;
            await RequestAsync("OPTIONS", "Require: org.wfa.wfd1.0", token).ConfigureAwait(false);
        }
        else if (trigger == "SETUP" && _session is null && !AwaitingSetup)
        {
            var transport = $"Transport: RTP/AVP/UDP;unicast;client_port={rtpPort}-{rtpPort + 1}";
            await RequestAsync("SETUP", transport, token).ConfigureAwait(false);
        }
        else if (_session is not null && trigger == (Playing ? "PAUSE" : "PLAY") &&
            !_pending.ContainsValue(trigger))
        {
            await RequestAsync(trigger, $"Session: {_session}", token).ConfigureAwait(false);
        }
        return true;
    }

    private async Task HandleResponseAsync(WfdRtspMessage message, string status, CancellationToken token)
    {
        if (message.CSeq == 0 || message.CSeq > _sequence)
            throw new InvalidDataException("投屏 RTSP 响应序号无效。");
        // 可选的 IDR 请求可能被拒绝或没有回执，不能让它们累积或中断播放。
        if (!_pending.Remove(message.CSeq, out var method)) return;
        MediaTrace.Log.Packet($"RTSP <- {method} seq={message.CSeq} ok={status == "200"}");
        if (status != "200")
            throw new InvalidDataException($"投屏设备拒绝了 RTSP {method} 请求。");

        switch (method)
        {
            case "SETUP":
                _session = message.Session?.Split(';', 2)[0].Trim();
                if (string.IsNullOrEmpty(_session))
                    throw new InvalidDataException("投屏设备未返回 RTSP 会话标识。");
                Media = new WfdRtp(peer.Address, message.Transport);
                MediaTrace.Log.Packet($"RTSP SETUP client={rtpPort}-{rtpPort + 1} server={Media.RtpEndpoint?.Port}-{Media.RtcpEndpoint?.Port}");
                await prepareMedia(Media, token).ConfigureAwait(false);
                await RequestAsync("PLAY", $"Session: {_session}", token).ConfigureAwait(false);
                break;
            case "PLAY":
                Playing = true;
                await RequestIdrAsync(token).ConfigureAwait(false);
                break;
            case "PAUSE":
                Playing = false;
                break;
        }
    }

    private ValueTask RequestAsync(string method, string header, CancellationToken token, string body = "")
    {
        var url = method == "OPTIONS" ? "*" : _url;
        var sequence = ++_sequence;
        MediaTrace.Log.Packet($"RTSP -> {method} seq={sequence} body={body.Length}");
        if (method is "OPTIONS" or "SETUP" or "PLAY" or "PAUSE")
            _pending.Add(sequence, method);
        return rtsp.WriteAsync($"{method} {url} RTSP/1.0", sequence, header, body, token);
    }

    internal ValueTask RequestIdrAsync(CancellationToken token) =>
        RequestAsync("SET_PARAMETER", $"Session: {_session}", token, "wfd_idr_request\r\n");

    internal async Task TryTeardownAsync()
    {
        if (string.IsNullOrEmpty(_session)) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await RequestAsync("TEARDOWN", $"Session: {_session}", timeout.Token).ConfigureAwait(false);
            // 停止时可能还排着 IDR 回执，只把本次 TEARDOWN 的响应当作确认。
            while (await rtsp.ReadAsync(timeout.Token).ConfigureAwait(false) is { } response)
            {
                if (response.CSeq == _sequence && response.StartLine.StartsWith("RTSP/1.0 ", StringComparison.Ordinal))
                    break;
                timeout.Token.ThrowIfCancellationRequested();
            }
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidDataException
            or OperationCanceledException)
        {
            // 对端已断开或未确认，保留退出会话的原始原因。
        }
    }

    private string? SetParameters(string body)
    {
        string? trigger = null;
        foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = line.Split(':', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2) continue;
            if (pair[0] == "wfd_trigger_method") trigger = pair[1];
            if (pair[0] != "wfd_presentation_URL") continue;

            // URL 仅用作现有 RTSP 连接上的请求目标，不能改变已认证的收发端点。
            var target = pair[1].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (target is null || !Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != "rtsp" ||
                uri.Host.Length == 0 || target.Any(char.IsControl))
                throw new InvalidDataException("投屏设备提供的 RTSP 地址无效。");
            _url = target;
        }
        return trigger;
    }

    private string Capabilities(string request)
    {
        var result = new StringBuilder();
        foreach (var line in request.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Split(':', 2)[0].Trim();
            var value = name switch
            {
                "wfd_audio_codecs" => "AAC 00000001 00",
                "wfd_audio_codecs_v2" => "0 2 0 0",
                // 相机预览只通告本次 configure 确认的尺寸和对应的 SP 保护能力。
                "wfd_video_formats" => cameraVideoFormats ??
                    "28 00 03 1f 00000020 00000000 00000000 00 0000 0000 00 none none",
                "wfd_content_SP_protection" when cameraVideoFormats != null => XiaomiCameraStream.ContentProtection,
                "wfd_client_rtp_ports" => $"RTP/AVP/UDP;unicast {rtpPort} 0 mode=play",
                "wfd_coupled_sink" => "00 none",
                "wfd_connector_type" => "05",
                "wfd_uibc_setting" => "disable",
                "wfd_content_protection" or "wfd_display_edid" or "wfd_uibc_capability"
                    or "wfd_standby_resume_capability" or "wfd_3d_video_formats" => "none",
                _ => null,
            };
            if (value is not null) result.Append($"{name}: {value}\r\n");
        }
        return result.ToString();
    }
}
