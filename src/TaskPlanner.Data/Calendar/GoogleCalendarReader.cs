using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Calendar;

namespace TaskPlanner.Data.Calendar;

/// <summary>
/// События Google Календаря через Calendar API v3 (ФТ-6, PLAN 2.14). Токен доступа при необходимости
/// обновляется по refresh_token; повторяющиеся события разворачиваются сервером (singleEvents=true).
/// </summary>
public sealed class GoogleCalendarClient(HttpClient http, GoogleClientOptions client, IGoogleTokenStore tokens,
    IClock clock, TimeZoneInfo zone)
{
    public const string EventsEndpoint = "https://www.googleapis.com/calendar/v3/calendars/";

    public bool IsConfigured => client.IsConfigured;
    public bool IsSignedIn => tokens.Load() != null;

    /// <summary>Обмен кода из браузера на токены (после входа).</summary>
    public async Task SignInWithCodeAsync(string code, string verifier, string redirectUri, CancellationToken ct = default)
    {
        RequireConfigured();
        var json = await PostFormAsync(GoogleOAuth.CodeExchangeForm(client, code, verifier, redirectUri), ct);
        tokens.Save(GoogleOAuth.ParseTokenResponse(json, clock.Now));
    }

    public void SignOut() => tokens.Clear();

    public async Task<IReadOnlyList<ImportedEvent>> ListEventsAsync(string calendarId, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct = default)
    {
        RequireConfigured();
        var result = new List<ImportedEvent>();
        string? page = null;
        var retried = false;
        while (true)
        {
            var url = EventsEndpoint + Uri.EscapeDataString(calendarId) + "/events" +
                      "?singleEvents=true&orderBy=startTime&maxResults=250" +
                      "&timeMin=" + Uri.EscapeDataString(from.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)) +
                      "&timeMax=" + Uri.EscapeDataString(to.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)) +
                      (page != null ? "&pageToken=" + Uri.EscapeDataString(page) : string.Empty);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(forceRefresh: false, ct));
            using var response = await http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized && !retried)
            {
                retried = true; // токен отозван раньше срока — обновить один раз и повторить
                await AccessTokenAsync(forceRefresh: true, ct);
                continue;
            }
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(response.StatusCode switch
                {
                    HttpStatusCode.NotFound => $"Календарь Google «{calendarId}» не найден.",
                    HttpStatusCode.Forbidden => "Google запретил доступ к календарю (проверьте, что Calendar API включён в Google Cloud Console).",
                    _ => $"Google Календарь ответил ошибкой {(int)response.StatusCode}."
                });

            var (events, next) = GoogleEventsParser.Parse(body, zone);
            result.AddRange(events);
            if (next == null)
                return result;
            page = next;
        }
    }

    private async Task<string> AccessTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        var current = tokens.Load() ?? throw new InvalidOperationException("Войдите в Google: «Календарь» → «Календари…» → «Войти через Google».");
        if (!forceRefresh && !current.IsExpired(clock.Now))
            return current.AccessToken;
        if (string.IsNullOrEmpty(current.RefreshToken))
            throw new InvalidOperationException("Срок входа в Google истёк — войдите заново.");

        string json;
        try
        {
            json = await PostFormAsync(GoogleOAuth.RefreshForm(client, current.RefreshToken), ct);
        }
        catch (InvalidOperationException)
        {
            tokens.Clear(); // refresh_token отозван — без нового входа дальше не продвинуться
            throw;
        }
        var refreshed = GoogleOAuth.ParseTokenResponse(json, clock.Now, current.RefreshToken);
        tokens.Save(refreshed);
        return refreshed.AccessToken;
    }

    /// <summary>POST на сервер токенов; ошибки OAuth превращаются в понятные сообщения.</summary>
    private async Task<string> PostFormAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync(GoogleOAuth.TokenEndpoint, content, ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode && !json.Contains("\"error\"", StringComparison.Ordinal))
            throw new InvalidOperationException($"Сервер входа Google ответил ошибкой {(int)response.StatusCode}.");
        if (!response.IsSuccessStatusCode)
            GoogleOAuth.ParseTokenResponse(json, clock.Now); // бросит исключение с описанием ошибки
        return json;
    }

    private void RequireConfigured()
    {
        if (!client.IsConfigured)
            throw new InvalidOperationException(
                "Не настроен OAuth-клиент Google: укажите Google:ClientId и Google:ClientSecret в appsettings.Local.json.");
    }
}

/// <summary>Источник календаря по адресу: «google:…» — Google Calendar API, остальное — файл или ссылка .ics.</summary>
public sealed class CompositeCalendarSourceReader(ICalendarSourceReader ics, GoogleCalendarClient google) : ICalendarSourceReader
{
    public Task<IReadOnlyList<ImportedEvent>> ReadAsync(string source, DateTimeOffset from, DateTimeOffset to,
        CancellationToken ct = default) =>
        GoogleOAuth.IsGoogleSource(source)
            ? google.ListEventsAsync(GoogleOAuth.CalendarIdOf(source), from, to, ct)
            : ics.ReadAsync(source, from, to, ct);
}

/// <summary>Токены только в памяти — для тестов и запуска без приложения.</summary>
public sealed class MemoryGoogleTokenStore : IGoogleTokenStore
{
    private GoogleTokens? _tokens;
    public GoogleTokens? Load() => _tokens;
    public void Save(GoogleTokens tokens) => _tokens = tokens;
    public void Clear() => _tokens = null;
}
