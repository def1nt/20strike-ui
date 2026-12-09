using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace _20strike_ui.Data.ComputersV2;

/// <summary>
/// Dedicated API client for the v2 inventory endpoints. Talks ONLY to the v2 backend and
/// normalizes every response into internal camelCase models via <see cref="ComputersV2Mapper"/>.
/// All requests are cancellable; timeouts are classified separately from user aborts.
/// </summary>
public sealed class ComputersV2Client : IComputersV2Client
{
    private readonly HttpClient _http;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // Detail responses are large (Software/Processes can be huge), so they get a generous timeout.
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DetailTimeout = TimeSpan.FromSeconds(60);

    public ComputersV2Client(HttpClient http, string baseUrl)
    {
        _http = http;
        if (_http.BaseAddress is null)
        {
            _http.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
        }

        // The problems endpoint rejects requests without an explicit JSON Accept header.
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // Per-call timeouts are applied via linked CancellationTokenSource below.
        _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async Task<IReadOnlyList<ComputerSummary>> GetComputersAsync(CancellationToken ct = default)
    {
        var dtos = await SendAsync<List<ComputerDto>>("computers", ct, DefaultTimeout).ConfigureAwait(false);
        return ComputersV2Mapper.MapComputers(dtos);
    }

    /// <summary>
    /// Fetches the full computer list with locations (GET /v2/computers). One call supplies every
    /// marker the map has to draw plus the computers still missing one (Location null).
    /// </summary>
    public async Task<IReadOnlyList<ComputerLocationSummary>> GetComputersWithLocationsAsync(CancellationToken ct = default)
    {
        var dtos = await SendAsync<List<ComputerDto>>("computers", ct, DefaultTimeout).ConfigureAwait(false);
        return ComputersV2Mapper.MapComputersWithLocations(dtos);
    }

    /// <summary>
    /// Gets one computer's location (GET /v2/location/{name}). The backend answers 404 both for an
    /// unknown computer and for a computer without a location; both cases map to <c>null</c> — for
    /// the map that simply means "no marker to draw".
    /// </summary>
    public async Task<MapPoint?> GetLocationAsync(string computerName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(computerName))
        {
            return null;
        }

        var url = $"location/{Uri.EscapeDataString(computerName.Trim())}";
        var dto = await SendAsync<LocationDto?>(url, ct, DefaultTimeout, allowNotFound: true).ConfigureAwait(false);
        return ComputersV2Mapper.MapLocation(dto);
    }

    /// <summary>
    /// Saves a computer's location via POST /v2/location/{name}. The complete MapData object is
    /// always sent (X, Y, Description, Phone): the backend replaces the location wholesale and any
    /// omitted field would be reset to its empty default. Throws on failure — in particular with a
    /// descriptive error when the computer record does not exist, since the server never creates
    /// records here.
    /// </summary>
    public async Task SaveLocationAsync(string computerName, MapPoint location, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(computerName))
        {
            throw new ArgumentException("Имя компьютера не задано.", nameof(computerName));
        }

        var url = $"location/{Uri.EscapeDataString(computerName.Trim())}";
        var body = new LocationDto
        {
            X = location.X,
            Y = location.Y,
            Description = location.Description,
            Phone = location.Phone,
        };
        await SendContentAsync(HttpMethod.Post, url, body, ct, DefaultTimeout).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes a computer's location via DELETE /v2/location/{name}. The endpoint is undocumented on
    /// the backend but expected to behave idempotently, so both 200 and 404 count as success.
    /// </summary>
    public async Task DeleteLocationAsync(string computerName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(computerName))
        {
            return;
        }

        var url = $"location/{Uri.EscapeDataString(computerName.Trim())}";
        await SendContentAsync(HttpMethod.Delete, url, body: null, ct, DefaultTimeout, allowNotFound: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Searches computers by exactly one parameter via the v2 search endpoints:
    /// GET /v2/search/user/{username}, /v2/search/hardware/{hardwareName},
    /// /v2/search/software/{softwareName}, /v2/search/mac/{macAddress},
    /// /v2/search/process/{processName}. Each returns a flat JSON
    /// array of computer names (possibly empty). A blank query short-circuits to an empty list.
    /// </summary>
    public async Task<IReadOnlyList<ComputerSummary>> SearchComputersAsync(
        ComputerSearchType type, string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<ComputerSummary>();
        }

        var segment = type switch
        {
            ComputerSearchType.Username => "user",
            ComputerSearchType.Hardware => "hardware",
            ComputerSearchType.Software => "software",
            ComputerSearchType.Mac => "mac",
            ComputerSearchType.Process => "process",
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
        };

        var url = $"search/{segment}/{Uri.EscapeDataString(query.Trim())}";
        var raw = await SendAsync<List<string>>(url, ct, DefaultTimeout).ConfigureAwait(false);
        return ComputersV2Mapper.MapSearchResults(raw);
    }

    /// <summary>Returns <c>null</c> when the computer does not exist (404) or the name is invalid.</summary>
    public async Task<ComputerDetail?> GetComputerByNameAsync(string computerName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(computerName))
        {
            return null;
        }

        var url = $"computers/{Uri.EscapeDataString(computerName.Trim())}";
        var dto = await SendAsync<DetailDto?>(url, ct, DetailTimeout, allowNotFound: true).ConfigureAwait(false);
        return dto is null ? null : ComputersV2Mapper.MapDetail(dto);
    }

    /// <summary>
    /// Fetches ping statuses. The /ping endpoint is rate-limited by the backend (HTTP 429 with a
    /// text/plain body). Calls are therefore serialized process-wide (all circuits share the same
    /// backend), rejected responses trigger a short back-off, and the last known good payload is
    /// served while the endpoint is throttled. A burst of initial loads (prerender + circuit,
    /// several users) never surfaces as an error: either fresh data, stale data or a retryable
    /// <see cref="ComputersV2RateLimitedException"/> comes back.
    /// </summary>
    public async Task<IReadOnlyList<PingInfo>> GetPingAsync(CancellationToken ct = default)
    {
        Task<IReadOnlyList<PingInfo>> shared;
        lock (PingSync)
        {
            if (DateTimeOffset.UtcNow < _pingBlockedUntil)
            {
                if (_lastKnownPings is { Count: > 0 } cached)
                {
                    return cached; // endpoint known-throttled; serve the last known payload
                }

                throw new ComputersV2RateLimitedException(
                    "Сервер перегружен (лимит запросов к /ping). Повторите попытку через несколько секунд.");
            }

            shared = _inFlightPing ??= LoadPingCoreAsync(this);
        }

        try
        {
            return await shared.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // Keep the shared task published until it completes so late joiners coalesce onto the
            // same request; drop it afterwards so the next poll issues a fresh call.
            if (shared.IsCompleted)
            {
                _ = Interlocked.CompareExchange(ref _inFlightPing, null, shared);
            }
        }
    }

    /// <summary>True when the /ping endpoint is currently known to be throttled (stale data is being served).</summary>
    public bool IsPingThrottled
    {
        get
        {
            lock (PingSync)
            {
                return DateTimeOffset.UtcNow < _pingBlockedUntil;
            }
        }
    }

    // ---------- Ping throttling state (process-wide: every circuit talks to the same backend) ----------

    private static readonly object PingSync = new();
    private static Task<IReadOnlyList<PingInfo>>? _inFlightPing;
    private static DateTimeOffset _pingBlockedUntil;             // do not hit /ping before this instant
    private static TimeSpan _pingBackoff = PingInitialBackoff;   // grows exponentially while throttled
    private static IReadOnlyList<PingInfo>? _lastKnownPings;     // last successful payload

    private static readonly TimeSpan PingInitialBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PingMaxBackoff = TimeSpan.FromSeconds(15);

    private static async Task<IReadOnlyList<PingInfo>> LoadPingCoreAsync(ComputersV2Client client)
    {
        try
        {
            // No caller token here: the request is shared by all waiting circuits. The per-call
            // timeout inside SendAsync still applies.
            var dtos = await client.SendAsync<List<PingDto>>("ping", CancellationToken.None, DefaultTimeout).ConfigureAwait(false);
            var mapped = ComputersV2Mapper.MapPing(dtos);

            lock (PingSync)
            {
                _pingBackoff = PingInitialBackoff;
                _pingBlockedUntil = default;
                _lastKnownPings = mapped;
            }

            return mapped;
        }
        catch (ComputersV2RateLimitedException)
        {
            lock (PingSync)
            {
                _pingBlockedUntil = DateTimeOffset.UtcNow.Add(_pingBackoff);
                _pingBackoff = TimeSpan.FromTicks(Math.Min(_pingBackoff.Ticks * 2, PingMaxBackoff.Ticks));
                if (_lastKnownPings is { Count: > 0 } cached)
                {
                    return cached; // stay silent; the polling loop keeps retrying in the background
                }
            }
            throw;
        }
    }

    /// <summary>Returns an empty list when the computer does not exist (404) or the name is invalid.</summary>
    public async Task<IReadOnlyList<ProblemInfo>> GetProblemsAsync(string computerName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(computerName))
        {
            return Array.Empty<ProblemInfo>();
        }

        var url = $"problems/{Uri.EscapeDataString(computerName.Trim())}";
        var dtos = await SendAsync<List<ProblemDto>>(url, ct, DefaultTimeout, allowNotFound: true).ConfigureAwait(false);
        return ComputersV2Mapper.MapProblems(dtos);
    }

    /// <summary>
    /// Fetches the login-to-full-name map from GET /v2/users. The response is a flat JSON object
    /// mapping lowercased logins to display names (e.g. {"ivanov-av": "Иван Иванов"}). Loaded once
    /// per circuit through <see cref="ComputersV2Cache"/>; failures surface as typed exceptions so
    /// callers can fall back to showing the raw username.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetUsersAsync(CancellationToken ct = default)
    {
        var raw = await SendAsync<Dictionary<string, string>>("users", ct, DefaultTimeout).ConfigureAwait(false);
        return ComputersV2Mapper.MapUsers(raw);
    }

    /// <summary>
    /// GET with typed timeout and error classification. Success responses are parsed as JSON
    /// straight from the stream (the backend sends 200 + application/json). Failures carry a
    /// text/plain body with a proper status code: 429 (and 5xx whose body looks throttled) maps
    /// to the retryable <see cref="ComputersV2RateLimitedException"/>, everything else to a
    /// descriptive <see cref="ComputersV2ApiException"/>. No response body is ever buffered.
    /// </summary>
    private async Task<T?> SendAsync<T>(string url, CancellationToken ct, TimeSpan timeout, bool allowNotFound = false)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ComputersV2TimeoutException($"Превышено время ожидания ответа GET /{url}");
        }
        catch (HttpRequestException ex)
        {
            throw new ComputersV2ApiException(null, $"Сетевая ошибка при обращении к GET /{url}: {ex.Message}");
        }

        var status = response.StatusCode;
        if (allowNotFound && status == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return default;
        }

        // Throttled/server-side failures: read the (small) error body so rate-limit responses get
        // a dedicated, retryable exception instead of a generic "server error".
        if (status == HttpStatusCode.TooManyRequests || (int)status >= 500)
        {
            var raw = await TryReadBodyAsync(response, timeoutCts.Token).ConfigureAwait(false);
            response.Dispose();
            if (status == HttpStatusCode.TooManyRequests || IsThrottledBody(raw))
            {
                throw new ComputersV2RateLimitedException($"Сервер перегружен (GET /{url}): {DescribeBody(raw)}");
            }
            throw new ComputersV2ApiException(status, $"Ошибка сервера {(int)status} для GET /{url}: {DescribeBody(raw)}");
        }

        if (!response.IsSuccessStatusCode)
        {
            var raw = await TryReadBodyAsync(response, timeoutCts.Token).ConfigureAwait(false);
            response.Dispose();
            throw new ComputersV2ApiException(status, $"Ошибка сервера {(int)status} для GET /{url}: {DescribeBody(raw)}");
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ComputersV2TimeoutException($"Превышено время ожидания данных GET /{url}");
        }
        catch (JsonException)
        {
            throw new ComputersV2ApiException(status, $"Некорректный ответ сервера для GET /{url}: тело ответа не является JSON.");
        }
    }

    /// <summary>
    /// Sends a request with an optional JSON body (POST/PUT/DELETE) and classifies failures exactly
    /// like <see cref="SendAsync{T}"/>: per-call timeout, retryable rate limiting, otherwise a
    /// descriptive <see cref="ComputersV2ApiException"/>. Success responses carry a text/plain body
    /// ("Location saved"), which is read for error descriptions only and never parsed as JSON.
    /// </summary>
    private async Task SendContentAsync(
        HttpMethod method, string url, object? body, CancellationToken ct, TimeSpan timeout, bool allowNotFound = false)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ComputersV2TimeoutException($"Превышено время ожидания ответа {method} /{url}");
        }
        catch (HttpRequestException ex)
        {
            throw new ComputersV2ApiException(null, $"Сетевая ошибка при обращении к {method} /{url}: {ex.Message}");
        }

        var status = response.StatusCode;
        if (allowNotFound && status == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return;
        }

        if (status == HttpStatusCode.TooManyRequests || (int)status >= 500)
        {
            var raw = await TryReadBodyAsync(response, timeoutCts.Token).ConfigureAwait(false);
            response.Dispose();
            if (status == HttpStatusCode.TooManyRequests || IsThrottledBody(raw))
            {
                throw new ComputersV2RateLimitedException($"Сервер перегружен ({method} /{url}): {DescribeBody(raw)}");
            }
            throw new ComputersV2ApiException(status, $"Ошибка сервера {(int)status} для {method} /{url}: {DescribeBody(raw)}");
        }

        if (!response.IsSuccessStatusCode)
        {
            var raw = await TryReadBodyAsync(response, timeoutCts.Token).ConfigureAwait(false);
            response.Dispose();
            throw new ComputersV2ApiException(status, $"Ошибка сервера {(int)status} для {method} /{url}: {DescribeBody(raw)}");
        }

        response.Dispose();
    }

    private static bool IsThrottledBody(string? body)
    {
        if (body is null)
        {
            return false;
        }
        return body.Contains("server is busy", StringComparison.OrdinalIgnoreCase)
            || body.Contains("too many requests", StringComparison.OrdinalIgnoreCase)
            || body.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
    }

    private static string DescribeBody(string? body)
    {
        var b = body?.Trim();
        if (string.IsNullOrEmpty(b))
        {
            return "пустой ответ";
        }
        return b.Length <= 160 ? b : b[..160] + "…";
    }

    private static async Task<string?> TryReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}