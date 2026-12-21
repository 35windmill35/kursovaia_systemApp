using System.Net;
using System.Text;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Calendar;
using TaskPlanner.Data.Calendar;
using Xunit;

namespace TaskPlanner.Data.Tests;

/// <summary>Поддельный сервер Google: отвечает по очереди и запоминает запросы.</summary>
internal sealed class FakeGoogle : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string? Body, string? Auth)> Requests { get; } = new();
    public Queue<(HttpStatusCode Status, string Body)> Responses { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request.Method, request.RequestUri!.ToString(), body, request.Headers.Authorization?.Parameter));
        var (status, json) = Responses.Dequeue();
        return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

internal sealed class Clock(DateTimeOffset now) : IClock
{
    public DateTimeOffset Now { get; set; } = now;
}

public class GoogleCalendarTests
{
    private static readonly TimeZoneInfo Msk = TimeZoneInfo.CreateCustomTimeZone("MSK", TimeSpan.FromHours(3), "MSK", "MSK");
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.FromHours(3));
    private static readonly GoogleClientOptions Client = new("client-id.apps.googleusercontent.com", "secret");

    private const string EventsJson = """
        {
          "items": [
            { "id": "a1", "status": "confirmed", "summary": "ВУЦ",
              "start": { "dateTime": "2026-12-22T08:30:00+03:00" }, "end": { "dateTime": "2026-12-22T17:30:00+03:00" } },
            { "id": "a2", "summary": "Новый год",
              "start": { "date": "2026-12-31" }, "end": { "date": "2027-01-01" } },
            { "id": "a3", "status": "cancelled", "summary": "Отменили",
              "start": { "dateTime": "2026-12-23T10:00:00Z" }, "end": { "dateTime": "2026-12-23T11:00:00Z" } },
            { "id": "a4", "transparency": "transparent", "summary": "Напоминание",
              "start": { "dateTime": "2026-12-23T10:00:00Z" }, "end": { "dateTime": "2026-12-23T11:00:00Z" } },
            { "id": "a5", "start": { "dateTime": "2026-12-24T10:00:00Z" }, "end": { "dateTime": "2026-12-24T11:00:00Z" } }
          ],
          "nextPageToken": "p2"
        }
        """;

    [Fact]
    public void Pkce_MatchesRfc7636Example()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
            GoogleOAuth.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
        var (verifier, challenge) = GoogleOAuth.CreatePkce();
        Assert.InRange(verifier.Length, 43, 128);
        Assert.DoesNotContain('=', verifier + challenge);
        Assert.Equal(GoogleOAuth.Challenge(verifier), challenge);
    }

    [Fact]
    public void AuthUrl_HasPkceOfflineAndReadOnlyScope()
    {
        var url = GoogleOAuth.BuildAuthUrl(Client.ClientId!, "http://127.0.0.1:51234/", "CH", "ST");
        Assert.StartsWith(GoogleOAuth.AuthEndpoint + "?", url);
        Assert.Contains("code_challenge=CH", url);
        Assert.Contains("code_challenge_method=S256", url);
        Assert.Contains("access_type=offline", url);
        Assert.Contains("state=ST", url);
        Assert.Contains(Uri.EscapeDataString(GoogleOAuth.Scope), url);
        Assert.Contains("redirect_uri=" + Uri.EscapeDataString("http://127.0.0.1:51234/"), url);
    }

    [Fact]
    public void Events_SkipCancelledAndFree_AllDayInLocalZone()
    {
        var (events, next) = GoogleEventsParser.Parse(EventsJson, Msk);

        Assert.Equal("p2", next);
        Assert.Equal(new[] { "a1", "a2", "a5" }, events.Select(e => e.ExternalId));
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 8, 30, 0, TimeSpan.FromHours(3)), events[0].Start);
        Assert.True(events[1].AllDay);
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.FromHours(3)), events[1].Start);
        Assert.Equal("(без названия)", events[2].Title);
    }

    [Fact]
    public void TokenResponse_KeepsPreviousRefreshToken_AndExplainsErrors()
    {
        var t = GoogleOAuth.ParseTokenResponse("""{"access_token":"A2","expires_in":3599,"token_type":"Bearer"}""", Now, "R1");
        Assert.Equal("A2", t.AccessToken);
        Assert.Equal("R1", t.RefreshToken);
        Assert.Equal(Now.AddSeconds(3599), t.ExpiresAt);
        Assert.True(t.IsExpired(Now.AddMinutes(59.5)));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            GoogleOAuth.ParseTokenResponse("""{"error":"invalid_grant"}""", Now));
        Assert.Contains("войдите в Google заново", ex.Message);
    }

    [Fact]
    public async Task ExpiredToken_IsRefreshed_ThenAllPagesLoaded()
    {
        var google = new FakeGoogle();
        google.Responses.Enqueue((HttpStatusCode.OK, """{"access_token":"NEW","expires_in":3600}"""));
        google.Responses.Enqueue((HttpStatusCode.OK, EventsJson));
        google.Responses.Enqueue((HttpStatusCode.OK, """{"items":[{"id":"b1","start":{"dateTime":"2026-12-25T10:00:00Z"},"end":{"dateTime":"2026-12-25T11:00:00Z"}}]}"""));
        var store = new MemoryGoogleTokenStore();
        store.Save(new GoogleTokens("OLD", "R1", Now.AddMinutes(-5)));
        var client = new GoogleCalendarClient(new HttpClient(google), Client, store, new Clock(Now), Msk);

        var events = await client.ListEventsAsync("primary", Now, Now.AddDays(7));

        Assert.Equal(4, events.Count);
        Assert.Equal(GoogleOAuth.TokenEndpoint, google.Requests[0].Url);
        Assert.Contains("grant_type=refresh_token", google.Requests[0].Body);
        Assert.Equal("NEW", google.Requests[1].Auth);
        Assert.Contains("singleEvents=true", google.Requests[1].Url);
        Assert.Contains("pageToken=p2", google.Requests[2].Url);
        Assert.Equal("NEW", store.Load()!.AccessToken);
        Assert.Equal("R1", store.Load()!.RefreshToken);
    }

    [Fact]
    public async Task Unauthorized_RefreshesOnceAndRetries()
    {
        var google = new FakeGoogle();
        google.Responses.Enqueue((HttpStatusCode.Unauthorized, """{"error":{"code":401}}"""));
        google.Responses.Enqueue((HttpStatusCode.OK, """{"access_token":"NEW","expires_in":3600}"""));
        google.Responses.Enqueue((HttpStatusCode.OK, """{"items":[]}"""));
        var store = new MemoryGoogleTokenStore();
        store.Save(new GoogleTokens("REVOKED", "R1", Now.AddHours(1)));
        var client = new GoogleCalendarClient(new HttpClient(google), Client, store, new Clock(Now), Msk);

        Assert.Empty(await client.ListEventsAsync("primary", Now, Now.AddDays(1)));
        Assert.Equal(3, google.Requests.Count);
        Assert.Equal("NEW", google.Requests[2].Auth);
    }

    [Fact]
    public async Task RevokedRefreshToken_ClearsTokens_AndAsksToSignIn()
    {
        var google = new FakeGoogle();
        google.Responses.Enqueue((HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""));
        var store = new MemoryGoogleTokenStore();
        store.Save(new GoogleTokens("OLD", "R1", Now.AddMinutes(-1)));
        var client = new GoogleCalendarClient(new HttpClient(google), Client, store, new Clock(Now), Msk);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListEventsAsync("primary", Now, Now.AddDays(1)));
        Assert.Contains("войдите в Google заново", ex.Message);
        Assert.Null(store.Load());
    }

    [Fact]
    public async Task NotConfigured_OrNotSignedIn_GivesClearMessage()
    {
        var notConfigured = new GoogleCalendarClient(new HttpClient(new FakeGoogle()), new GoogleClientOptions(null, null),
            new MemoryGoogleTokenStore(), new Clock(Now), Msk);
        var e1 = await Assert.ThrowsAsync<InvalidOperationException>(() => notConfigured.ListEventsAsync("primary", Now, Now));
        Assert.Contains("Google:ClientId", e1.Message);

        var notSignedIn = new GoogleCalendarClient(new HttpClient(new FakeGoogle()), Client,
            new MemoryGoogleTokenStore(), new Clock(Now), Msk);
        var e2 = await Assert.ThrowsAsync<InvalidOperationException>(() => notSignedIn.ListEventsAsync("primary", Now, Now));
        Assert.Contains("Войдите в Google", e2.Message);
    }

    [Fact]
    public async Task SignIn_ExchangesCodeWithVerifier()
    {
        var google = new FakeGoogle();
        google.Responses.Enqueue((HttpStatusCode.OK, """{"access_token":"A","refresh_token":"R","expires_in":3600}"""));
        var store = new MemoryGoogleTokenStore();
        var client = new GoogleCalendarClient(new HttpClient(google), Client, store, new Clock(Now), Msk);

        await client.SignInWithCodeAsync("CODE", "VERIFIER", "http://127.0.0.1:5000/");

        Assert.Contains("code_verifier=VERIFIER", google.Requests[0].Body);
        Assert.Contains("grant_type=authorization_code", google.Requests[0].Body);
        Assert.Equal("R", store.Load()!.RefreshToken);
        Assert.True(client.IsSignedIn);
    }

    [Fact]
    public async Task Composite_RoutesGoogleSources()
    {
        var google = new FakeGoogle();
        google.Responses.Enqueue((HttpStatusCode.OK, """{"items":[]}"""));
        var store = new MemoryGoogleTokenStore();
        store.Save(new GoogleTokens("A", "R", Now.AddHours(1)));
        var reader = new CompositeCalendarSourceReader(
            new IcsSourceReader(new HttpClient(new FakeGoogle()), Msk),
            new GoogleCalendarClient(new HttpClient(google), Client, store, new Clock(Now), Msk));

        await reader.ReadAsync(GoogleOAuth.PrimarySource, Now, Now.AddDays(1));
        Assert.Contains("/calendars/primary/events", google.Requests.Single().Url);
        await Assert.ThrowsAsync<FileNotFoundException>(() => reader.ReadAsync("C:/нет/такого.ics", Now, Now.AddDays(1)));
    }
}
