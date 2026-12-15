using System.Net.Http.Headers;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace BeamDesk.HostAgent;

public sealed class PortalClient
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly HttpClient _streamHttp;

    public PortalClient(Uri baseAddress)
    {
        if (!IsAllowedPortal(baseAddress))
            throw new ArgumentException("The BeamDesk portal must use HTTPS (plain HTTP is allowed only for localhost development).");
        _http = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(15) };
        _streamHttp = new HttpClient { BaseAddress = baseAddress, Timeout = Timeout.InfiniteTimeSpan };
    }

    public static bool IsAllowedPortal(Uri uri) =>
        uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    /// <summary>
    /// Opens the role-scoped live event stream (session, signal and host-only input
    /// events). The portal itself gates signal and input delivery by consent state.
    /// </summary>
    public async IAsyncEnumerable<SseEvent> StreamEventsAsync(JoinedSession session, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sessions/{session.SessionId}/event-token") { Content = JsonContent.Create(new { }) };
        tokenRequest.Headers.Add("x-session-token", session.Token);
        using var tokenResponse = await _http.SendAsync(tokenRequest, cancellationToken);
        await EnsureSuccess(tokenResponse);
        var grant = await tokenResponse.Content.ReadFromJsonAsync<EventGrant>(JsonOptions, cancellationToken) ?? throw new InvalidOperationException("Invalid portal response.");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/sessions/{session.SessionId}/events?access={Uri.EscapeDataString(grant.AccessToken)}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await _streamHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccess(response);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken));
        var parser = new SseParser();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) yield break;
            if (parser.Feed(line) is { } evt) yield return evt;
        }
    }

    public async Task SendSignalAsync(JoinedSession session, string kind, object payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/sessions/{session.SessionId}/signal") { Content = JsonContent.Create(new { kind, payload }) };
        request.Headers.Add("x-session-token", session.Token);
        using var response = await _http.SendAsync(request);
        await EnsureSuccess(response);
    }

    /// <summary>Short-lived TURN credentials, or an empty list when the deployment is direct-only.</summary>
    public async Task<IReadOnlyList<IceServerConfig>> GetIceServersAsync(JoinedSession session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/sessions/{session.SessionId}/ice-config");
        request.Headers.Add("x-session-token", session.Token);
        using var response = await _http.SendAsync(request);
        if (!response.IsSuccessStatusCode) return [];
        var config = await response.Content.ReadFromJsonAsync<IceConfigResponse>(JsonOptions);
        if (config?.IceServers is null || config.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) return [];
        return config.IceServers
            .Where(s => s.Urls is { Length: > 0 } && s.Urls.All(u => u.StartsWith("turn:", StringComparison.Ordinal) || u.StartsWith("turns:", StringComparison.Ordinal)))
            .Select(s => new IceServerConfig(s.Urls, s.Username ?? "", s.Credential ?? ""))
            .ToList();
    }

    public async Task<JoinedSession> JoinAsync(string code)
    {
        using var response = await _http.PostAsJsonAsync("api/sessions/join", new { code, agentNonce = Guid.NewGuid().ToString("N") });
        await EnsureSuccess(response);
        var result = await response.Content.ReadFromJsonAsync<JoinResponse>(JsonOptions) ?? throw new InvalidOperationException("Invalid portal response.");
        return new JoinedSession(result.SessionId, result.Token);
    }

    public Task<SessionStatus> GetSessionAsync(JoinedSession session) => SendForStatusAsync(HttpMethod.Get, $"api/sessions/{session.SessionId}", session.Token);
    public Task<SessionStatus> HostActionAsync(JoinedSession session, string action) => SendForStatusAsync(HttpMethod.Post, $"api/sessions/{session.SessionId}/host-action", session.Token, new { action });

    public async Task EndAsync(JoinedSession session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/sessions/{session.SessionId}/end") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("x-session-token", session.Token);
        using var response = await _http.SendAsync(request);
        await EnsureSuccess(response);
    }

    private async Task<SessionStatus> SendForStatusAsync(HttpMethod method, string path, string token, object? payload = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("x-session-token", token);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        using var response = await _http.SendAsync(request);
        await EnsureSuccess(response);
        return await response.Content.ReadFromJsonAsync<SessionStatus>(JsonOptions) ?? throw new InvalidOperationException("Invalid portal response.");
    }

    private static async Task EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var message = $"Portal request failed ({(int)response.StatusCode}).";
        try
        {
            var raw = await response.Content.ReadAsStringAsync();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var error = JsonSerializer.Deserialize<ErrorResponse>(raw, JsonOptions);
                if (!string.IsNullOrWhiteSpace(error?.Error)) message = error.Error;
            }
        }
        catch (JsonException) { }
        throw new PortalRequestException((int)response.StatusCode, message);
    }

    private sealed record EventGrant(string AccessToken, long ExpiresAt);
    private sealed record IceServerResponse(string[] Urls, string? Username, string? Credential);
    private sealed record IceConfigResponse(IceServerResponse[]? IceServers, long ExpiresAt);
    private sealed record JoinResponse(string SessionId, string Token);
    private sealed record ErrorResponse(string Error);
}

public sealed class PortalRequestException(int statusCode, string message) : InvalidOperationException(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed record JoinedSession(string SessionId, string Token);
public sealed record SessionStatus(string State, long ExpiresAt);

public sealed record SseEvent(string Event, string Data);

/// <summary>Minimal text/event-stream parser (event + multi-line data; comments ignored).</summary>
public sealed class SseParser
{
    private string _event = "message";
    private readonly List<string> _data = [];

    public SseEvent? Feed(string line)
    {
        if (line.Length == 0)
        {
            if (_data.Count == 0) { _event = "message"; return null; }
            var result = new SseEvent(_event, string.Join('\n', _data));
            _event = "message";
            _data.Clear();
            return result;
        }
        if (line[0] == ':') return null;
        var colon = line.IndexOf(':');
        var field = colon < 0 ? line : line[..colon];
        var value = colon < 0 ? "" : line[(colon + 1)..];
        if (value.StartsWith(' ')) value = value[1..];
        if (field == "event") _event = value;
        else if (field == "data") _data.Add(value);
        return null;
    }
}
