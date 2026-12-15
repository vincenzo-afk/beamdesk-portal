using System.Text.Json;
using System.Text.Json.Nodes;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace BeamDesk.HostAgent;

public sealed record OutboundSignal(string Kind, JsonObject Payload);

public sealed record IceServerConfig(string[] Urls, string Username, string Credential);

/// <summary>
/// Encrypted (DTLS-SRTP) send-only video peer. The browser operator is the
/// offering peer, matching the Linux host: this side only answers, so it never
/// initiates a media connection on its own.
/// </summary>
public sealed class WebRtcSender : IDisposable
{
    private const int VideoClockRate = 90_000;
    private readonly RTCPeerConnection _peer;
    private readonly VpxVideoEncoder _encoder = new();
    private readonly Action<OutboundSignal> _send;
    private readonly object _encodeLock = new();
    private DateTime _lastFrameAt = DateTime.MinValue;
    private bool _forceKeyFrame = true;
    private volatile bool _connected;
    private volatile bool _disposed;

    public event Action<string>? StateChanged;

    /// <summary>Verifies the native VP8 encoder (vpxmd.dll and its managed dependencies) can load.</summary>
    public static bool EncoderAvailable()
    {
        try
        {
            using var encoder = new VpxVideoEncoder();
            var frame = encoder.EncodeVideo(16, 16, new byte[16 * 16 * 4], VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP8);
            return frame is { Length: > 0 };
        }
        catch (Exception ex)
        {
            HostLog.Write($"VP8 encoder unavailable: {ex.Message}");
            return false;
        }
    }

    public WebRtcSender(IEnumerable<IceServerConfig> iceServers, Action<OutboundSignal> send)
    {
        _send = send;
        var relayOnly = Environment.GetEnvironmentVariable("BEAMDESK_ICE_RELAY_ONLY") == "1";
        var configuration = new RTCConfiguration
        {
            // Acceptance switch: prove the TURN path works by refusing direct candidates.
            iceTransportPolicy = relayOnly ? RTCIceTransportPolicy.relay : RTCIceTransportPolicy.all,
            iceServers = iceServers.SelectMany(server => server.Urls.Select(url => new RTCIceServer
            {
                urls = url,
                username = server.Username,
                credential = server.Credential,
                credentialType = RTCIceCredentialType.password,
            })).ToList(),
        };
        _peer = new RTCPeerConnection(configuration);
        var track = new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.VP8, 96), MediaStreamStatusEnum.SendOnly);
        _peer.addTrack(track);
        _peer.onicecandidate += candidate =>
        {
            if (candidate is null || _disposed) return;
            var json = JsonNode.Parse(candidate.toJSON())!.AsObject();
            _send(new OutboundSignal("candidate", new JsonObject
            {
                ["candidate"] = json["candidate"]?.GetValue<string>(),
                ["sdpMid"] = json["sdpMid"]?.GetValue<string>() ?? "0",
                ["sdpMLineIndex"] = json["sdpMLineIndex"]?.GetValue<int>() ?? 0,
            }));
        };
        _peer.onconnectionstatechange += state =>
        {
            _connected = state == RTCPeerConnectionState.connected;
            if (_connected) _forceKeyFrame = true;
            StateChanged?.Invoke(state.ToString());
        };
    }

    public bool Connected => _connected;

    /// <summary>Handles a browser-originated signal. Answers from the browser are ignored.</summary>
    public async Task HandleSignalAsync(string kind, JsonElement payload)
    {
        if (_disposed) return;
        if (kind == "offer")
        {
            var sdp = payload.TryGetProperty("sdp", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (string.IsNullOrWhiteSpace(sdp)) throw new InvalidDataException("The WebRTC offer has no SDP.");
            var result = _peer.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = sdp });
            if (result != SetDescriptionResultEnum.OK) throw new InvalidDataException($"The WebRTC offer was rejected ({result}).");
            var answer = _peer.createAnswer(null);
            await _peer.setLocalDescription(answer);
            _send(new OutboundSignal("answer", new JsonObject { ["type"] = "answer", ["sdp"] = answer.sdp }));
        }
        else if (kind == "candidate")
        {
            var candidate = payload.TryGetProperty("candidate", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            if (string.IsNullOrWhiteSpace(candidate)) return; // end-of-candidates marker
            _peer.addIceCandidate(new RTCIceCandidateInit
            {
                candidate = candidate,
                sdpMid = payload.TryGetProperty("sdpMid", out var mid) && mid.ValueKind == JsonValueKind.String ? mid.GetString() : "0",
                sdpMLineIndex = payload.TryGetProperty("sdpMLineIndex", out var index) && index.TryGetUInt16(out var i) ? i : (ushort)0,
            });
        }
    }

    /// <summary>Encodes and sends one captured frame. Frames are dropped until the peer is connected.</summary>
    public void SendFrame(CapturedFrame frame)
    {
        if (!_connected || _disposed) return;
        lock (_encodeLock)
        {
            var now = DateTime.UtcNow;
            var elapsed = _lastFrameAt == DateTime.MinValue ? 1.0 / 15 : Math.Clamp((now - _lastFrameAt).TotalSeconds, 0.001, 1);
            _lastFrameAt = now;
            if (_forceKeyFrame) { _encoder.ForceKeyFrame(); _forceKeyFrame = false; }
            var encoded = _encoder.EncodeVideo(frame.Width, frame.Height, frame.Pixels, VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP8);
            if (encoded is { Length: > 0 }) _peer.SendVideo((uint)(elapsed * VideoClockRate), encoded);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _connected = false;
        try { _peer.close(); } catch { }
        lock (_encodeLock) _encoder.Dispose();
    }
}
