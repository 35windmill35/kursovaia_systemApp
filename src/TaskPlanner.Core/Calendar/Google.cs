using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TaskPlanner.Core.Calendar;

/// <summary>Токены доступа Google. Хранятся зашифрованными (DPAPI) — см. TaskPlanner.App.</summary>
public sealed record GoogleTokens(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt)
{
    /// <summary>Истёк или истечёт в ближайшую минуту — пора обновить.</summary>
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt - TimeSpan.FromMinutes(1);
}

/// <summary>Хранилище токенов Google на компьютере пользователя.</summary>
public interface IGoogleTokenStore
{
    GoogleTokens? Load();
    void Save(GoogleTokens tokens);
    void Clear();
}

/// <summary>OAuth-клиент из Google Cloud Console (тип «Desktop app»), задаётся в appsettings.Local.json.</summary>
public sealed record GoogleClientOptions(string? ClientId, string? ClientSecret)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}

/// <summary>
/// OAuth 2.0 для приложений на компьютере (ФТ-6, PLAN 2.14): вход в браузере, ответ на локальный адрес
/// 127.0.0.1 (loopback), защита кода PKCE (S256). Доступ только на чтение календаря.
/// </summary>
public static class GoogleOAuth
{
    public const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string Scope = "https://www.googleapis.com/auth/calendar.readonly";

    /// <summary>Подписка на Google Календарь хранится как источник «google:идентификатор_календаря».</summary>
    public const string SourcePrefix = "google:";
    public const string PrimarySource = SourcePrefix + "primary";

    public static bool IsGoogleSource(string? source) =>
        source != null && source.StartsWith(SourcePrefix, StringComparison.OrdinalIgnoreCase);

    public static string CalendarIdOf(string source) =>
        source.Length > SourcePrefix.Length ? source[SourcePrefix.Length..] : "primary";

    /// <summary>Пара PKCE: секрет (verifier) остаётся у приложения, в браузер уходит только его хеш.</summary>
    public static (string Verifier, string Challenge) CreatePkce()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        return (verifier, Challenge(verifier));
    }

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    /// <summary>Случайная метка, чтобы принять ответ только на свой запрос (защита от подмены).</summary>
    public static string CreateState() => Base64Url(RandomNumberGenerator.GetBytes(16));

    public static string BuildAuthUrl(string clientId, string redirectUri, string challenge, string state)
    {
        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = Scope,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["access_type"] = "offline", // нужен refresh_token, чтобы не входить заново каждый час
            ["prompt"] = "consent"
        };
        return AuthEndpoint + "?" + string.Join("&", query.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));
    }

    /// <summary>Тело запроса обмена кода на токены.</summary>
    public static Dictionary<string, string> CodeExchangeForm(GoogleClientOptions client, string code, string verifier,
        string redirectUri) => new()
    {
        ["client_id"] = client.ClientId!,
        ["client_secret"] = client.ClientSecret!,
        ["code"] = code,
        ["code_verifier"] = verifier,
        ["redirect_uri"] = redirectUri,
        ["grant_type"] = "authorization_code"
    };

    public static Dictionary<string, string> RefreshForm(GoogleClientOptions client, string refreshToken) => new()
    {
        ["client_id"] = client.ClientId!,
        ["client_secret"] = client.ClientSecret!,
        ["refresh_token"] = refreshToken,
        ["grant_type"] = "refresh_token"
    };

    /// <summary>
    /// Ответ сервера токенов. При обновлении Google не присылает refresh_token заново — сохраняется прежний.
    /// </summary>
    public static GoogleTokens ParseTokenResponse(string json, DateTimeOffset now, string? previousRefreshToken = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            var description = root.TryGetProperty("error_description", out var d) ? d.GetString() : null;
            throw new InvalidOperationException(error.GetString() switch
            {
                "invalid_grant" => "Доступ к Google отозван или устарел — войдите в Google заново.",
                "invalid_client" => "Неверный OAuth-клиент Google (Google:ClientId / Google:ClientSecret).",
                var e => $"Google отказал во входе: {description ?? e}"
            });
        }
        var access = root.GetProperty("access_token").GetString()
                     ?? throw new InvalidOperationException("Google не вернул токен доступа.");
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
        var refresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : previousRefreshToken;
        return new GoogleTokens(access, refresh, now.AddSeconds(expiresIn));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Разбор ответа Google Calendar API (events.list) в события для импорта.</summary>
public static class GoogleEventsParser
{
    /// <param name="zone">Пояс пользователя — для событий на весь день (у них только дата).</param>
    public static (IReadOnlyList<ImportedEvent> Events, string? NextPageToken) Parse(string json, TimeZoneInfo zone)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var result = new List<ImportedEvent>();
        if (root.TryGetProperty("items", out var items))
        {
            foreach (var e in items.EnumerateArray())
            {
                // Отменённые и помеченные «свободен» не занимают время
                if (Str(e, "status") == "cancelled" || Str(e, "transparency") == "transparent")
                    continue;
                if (!e.TryGetProperty("start", out var start) || !e.TryGetProperty("end", out var end))
                    continue;
                var id = Str(e, "id");
                if (string.IsNullOrEmpty(id))
                    continue;

                var allDay = start.TryGetProperty("date", out _);
                var s = ParseTime(start, zone);
                var f = ParseTime(end, zone);
                if (s == null || f == null || f < s)
                    continue;
                result.Add(new ImportedEvent(id, Str(e, "summary") ?? "(без названия)", s.Value, f.Value, allDay,
                    Str(e, "description")));
            }
        }
        var next = root.TryGetProperty("nextPageToken", out var t) ? t.GetString() : null;
        return (result, next);
    }

    private static DateTimeOffset? ParseTime(JsonElement point, TimeZoneInfo zone)
    {
        if (point.TryGetProperty("dateTime", out var dt) &&
            DateTimeOffset.TryParse(dt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            return value;
        if (point.TryGetProperty("date", out var d) &&
            DateOnly.TryParseExact(d.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            var local = date.ToDateTime(TimeOnly.MinValue);
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }
        return null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
