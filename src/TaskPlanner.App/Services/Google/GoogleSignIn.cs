using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TaskPlanner.Core.Calendar;
using TaskPlanner.Data.Calendar;

namespace TaskPlanner.App.Services.Google;

/// <summary>
/// Токены Google в файле %LocalAppData%\TaskPlanner\google.tokens, зашифрованные DPAPI
/// (ключом учётной записи Windows): прочитать их может только этот пользователь на этом компьютере.
/// </summary>
public sealed class DpapiGoogleTokenStore(string path) : IGoogleTokenStore
{
    private static readonly byte[] Entropy = "TaskPlanner.Google.v1"u8.ToArray();

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskPlanner", "google.tokens");

    public GoogleTokens? Load()
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var json = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<GoogleTokens>(json);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException)
        {
            return null; // файл повреждён или от другого пользователя — нужно войти заново
        }
    }

    public void Save(GoogleTokens tokens)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(tokens), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(path, data);
    }

    public void Clear()
    {
        if (File.Exists(path))
            File.Delete(path);
    }
}

/// <summary>
/// Вход в Google (OAuth 2.0 для приложений на компьютере): браузер открывает страницу Google,
/// после согласия Google перенаправляет на http://127.0.0.1:порт/, где ответ принимает это приложение.
/// </summary>
public sealed class GoogleSignIn(GoogleCalendarClient client, GoogleClientOptions options)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    public bool IsConfigured => options.IsConfigured;
    public bool IsSignedIn => client.IsSignedIn;

    public async Task SignInAsync(CancellationToken ct = default)
    {
        if (!options.IsConfigured)
            throw new InvalidOperationException(
                "Не настроен OAuth-клиент Google: укажите Google:ClientId и Google:ClientSecret в appsettings.Local.json (см. README).");

        var port = FreePort();
        var redirect = $"http://127.0.0.1:{port}/";
        var (verifier, challenge) = GoogleOAuth.CreatePkce();
        var state = GoogleOAuth.CreateState();

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();
        Process.Start(new ProcessStartInfo(GoogleOAuth.BuildAuthUrl(options.ClientId!, redirect, challenge, state))
        {
            UseShellExecute = true
        });

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        HttpListenerContext context;
        try
        {
            context = await listener.GetContextAsync().WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("Вход в Google не завершён за 3 минуты — попробуйте ещё раз.");
        }

        var query = context.Request.QueryString;
        var ok = query["state"] == state && !string.IsNullOrEmpty(query["code"]);
        await RespondAsync(context, ok
            ? "Вход выполнен. Можно закрыть эту вкладку и вернуться в планировщик."
            : "Вход не выполнен. Вернитесь в планировщик и попробуйте ещё раз.");

        if (query["error"] is { } error)
            throw new InvalidOperationException(error == "access_denied"
                ? "Доступ к календарю не разрешён."
                : $"Google вернул ошибку: {error}");
        if (!ok)
            throw new InvalidOperationException("Ответ Google не прошёл проверку — попробуйте ещё раз.");

        await client.SignInWithCodeAsync(query["code"]!, verifier, redirect, ct);
    }

    public void SignOut() => client.SignOut();

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task RespondAsync(HttpListenerContext context, string message)
    {
        var html = "<!DOCTYPE html><html lang=\"ru\"><meta charset=\"utf-8\"><title>Планировщик</title>" +
                   "<body style=\"font-family:Segoe UI,sans-serif;background:#efefef;display:flex;align-items:center;" +
                   "justify-content:center;height:100vh;margin:0\"><div style=\"background:#fff;border-radius:24px;" +
                   "padding:32px 40px;font-size:18px;color:#111\">" + WebUtility.HtmlEncode(message) + "</div></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }
}
