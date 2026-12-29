using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Assistant.Services;

public sealed record AuthSession(
    string UserId,
    string Username,
    string AccessToken,
    string RefreshToken,
    long ExpiresAt,
    bool MustChangePassword = false);

public sealed class AuthService
{
    private const string ProjectUrl = "https://icrccfsuviwyzorakskp.supabase.co";
    private const string PublishableKey = "sb_publishable_or52JpUrzq4doptPEMfuBA_QbBTWWi9";
    private const string FunctionUrl = ProjectUrl + "/functions/v1/auth";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    public Task<AuthSession> RegisterAsync(string username, string password, CancellationToken cancellationToken = default)
        => AuthenticateAsync("register", username, password, cancellationToken);

    public Task<AuthSession> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
        => AuthenticateAsync("login", username, password, cancellationToken);

    private static async Task<AuthSession> AuthenticateAsync(
        string action,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, FunctionUrl);
        request.Headers.TryAddWithoutValidation("apikey", PublishableKey);
        request.Content = JsonContent.Create(new
        {
            action,
            username,
            password
        });

        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw CreateAuthException(body, response.StatusCode);

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var user = root.GetProperty("user");
        var session = root.GetProperty("session");

        return new AuthSession(
            user.GetProperty("id").GetString() ?? throw new InvalidOperationException("Supabase did not return a user ID."),
            user.GetProperty("username").GetString() ?? username,
            session.GetProperty("access_token").GetString() ?? throw new InvalidOperationException("Supabase did not return an access token."),
            session.GetProperty("refresh_token").GetString() ?? throw new InvalidOperationException("Supabase did not return a refresh token."),
            session.TryGetProperty("expires_at", out var expiresAt) && expiresAt.TryGetInt64(out var value)
                ? value
                : DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600,
            user.TryGetProperty("must_change_password", out var mustChange) && mustChange.ValueKind == JsonValueKind.True);
    }

    public async Task<AuthSession?> RefreshAsync(
        string refreshToken,
        string fallbackUsername,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            ProjectUrl + "/auth/v1/token?grant_type=refresh_token");
        request.Headers.TryAddWithoutValidation("apikey", PublishableKey);
        request.Content = JsonContent.Create(new { refresh_token = refreshToken });

        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            return null;

        if (!response.IsSuccessStatusCode)
            throw new AuthServiceException(ReadError(body, response.StatusCode));

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var user = root.GetProperty("user");
        var metadata = user.TryGetProperty("user_metadata", out var userMetadata)
            ? userMetadata
            : default;

        var username = metadata.ValueKind == JsonValueKind.Object &&
                       metadata.TryGetProperty("username", out var usernameElement)
            ? usernameElement.GetString() ?? fallbackUsername
            : fallbackUsername;

        var expiresAtValue = root.TryGetProperty("expires_at", out var expiresAt) &&
                             expiresAt.TryGetInt64(out var parsedExpiresAt)
            ? parsedExpiresAt
            : DateTimeOffset.UtcNow.ToUnixTimeSeconds() +
              (root.TryGetProperty("expires_in", out var expiresIn) && expiresIn.TryGetInt64(out var seconds)
                  ? seconds
                  : 3600);

        var appMetadata = user.TryGetProperty("app_metadata", out var appMeta) ? appMeta : default;
        var mustChangePassword = appMetadata.ValueKind == JsonValueKind.Object &&
                                 appMetadata.TryGetProperty("must_change_password", out var mustChange) &&
                                 mustChange.ValueKind == JsonValueKind.True;

        return new AuthSession(
            user.GetProperty("id").GetString() ?? throw new InvalidOperationException("Supabase did not return a user ID."),
            username,
            root.GetProperty("access_token").GetString() ?? throw new InvalidOperationException("Supabase did not return an access token."),
            root.GetProperty("refresh_token").GetString() ?? throw new InvalidOperationException("Supabase did not return a refresh token."),
            expiresAtValue,
            mustChangePassword);
    }


    public async Task SubmitPasswordResetRequestAsync(string username, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            ProjectUrl + "/functions/v1/admin-tools");
        request.Headers.TryAddWithoutValidation("apikey", PublishableKey);
        request.Content = JsonContent.Create(new { action = "submit_reset_request", username });
        using var response = await Http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new AuthServiceException("Слишком много запросов. Попробуйте позже.");
            throw new AuthServiceException("Не удалось отправить запрос. Попробуйте позже.");
        }
    }

    public async Task SignOutAsync(AuthSession session, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ProjectUrl + "/auth/v1/logout");
        request.Headers.TryAddWithoutValidation("apikey", PublishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        using var response = await Http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Unauthorized)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new AuthServiceException(ReadError(body, response.StatusCode));
        }
    }

    private static AuthServiceException CreateAuthException(string body, HttpStatusCode statusCode)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var banCode = root.TryGetProperty("code", out var code) &&
                code.ValueKind == JsonValueKind.String ? code.GetString() : null;
            if (banCode is "ACCOUNT_BANNED" or "IP_BANNED" or "ACCOUNT_AND_IP_BANNED")
            {
                var isIpBanned = banCode is "IP_BANNED" or "ACCOUNT_AND_IP_BANNED";
                var reason = root.TryGetProperty("reason", out var reasonElement) &&
                             reasonElement.ValueKind == JsonValueKind.String
                    ? reasonElement.GetString()
                    : null;
                DateTimeOffset? bannedUntil = null;
                if (root.TryGetProperty("banned_until", out var untilElement) &&
                    untilElement.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(untilElement.GetString(), out var parsedUntil))
                    bannedUntil = parsedUntil;

                DateTimeOffset? bannedAt = null;
                if (root.TryGetProperty("banned_at", out var atElement) &&
                    atElement.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(atElement.GetString(), out var parsedAt))
                    bannedAt = parsedAt;

                var bannedByUsername = root.TryGetProperty("banned_by_username", out var actorElement) &&
                    actorElement.ValueKind == JsonValueKind.String ? actorElement.GetString() : null;
                var bannedByAvatarUrl = root.TryGetProperty("banned_by_avatar_url", out var avatarElement) &&
                    avatarElement.ValueKind == JsonValueKind.String ? avatarElement.GetString() : null;
                var bannedByRole = root.TryGetProperty("banned_by_role", out var roleElement) &&
                    roleElement.ValueKind == JsonValueKind.String ? roleElement.GetString() : null;

                return new AuthServiceException(
                    "Этот аккаунт заблокирован.",
                    isBanned: true,
                    banReason: string.IsNullOrWhiteSpace(reason) ? "Причина не указана." : reason,
                    bannedUntil: bannedUntil,
                    bannedAt: bannedAt,
                    bannedByUsername: bannedByUsername,
                    bannedByAvatarUrl: bannedByAvatarUrl,
                    bannedByRole: bannedByRole,
                    isIpBanned: isIpBanned,
                    statusCode: statusCode);
            }
        }
        catch (JsonException)
        {
            // Fall back to the regular authentication error mapping.
        }

        return new AuthServiceException(ReadError(body, statusCode), statusCode: statusCode);
    }

    private static string ReadError(string body, HttpStatusCode statusCode)
    {
        string? serverMessage = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
                serverMessage = error.GetString();
            else if (document.RootElement.TryGetProperty("message", out var message) &&
                     message.ValueKind == JsonValueKind.String)
                serverMessage = message.GetString();
        }
        catch (JsonException)
        {
            // The gateway may return a non-JSON error body.
        }

        return serverMessage switch
        {
            "This login is unavailable or the account could not be created." =>
                "Этот логин уже занят или аккаунт не удалось создать.",
            "This login is unavailable." => "Этот логин уже занят.",
            "Incorrect login or password." => "Неверный логин или пароль.",
            "User is banned" or "user is banned" or "User account is banned" or "user account is banned" =>
                "Этот аккаунт заблокирован. Вход запрещён. Обратитесь к администратору Assistant.",
            "Too many attempts. Try again later." => "Слишком много попыток. Попробуйте позже.",
            "Account created, but sign-in failed. Try signing in." =>
                "Аккаунт создан, но автоматический вход не удался. Попробуйте войти вручную.",
            _ when statusCode == HttpStatusCode.TooManyRequests =>
                "Слишком много попыток. Попробуйте позже.",
            _ when statusCode == HttpStatusCode.ServiceUnavailable =>
                "Сервис временно недоступен. Попробуйте позже.",
            _ => "Не удалось связаться с сервисом авторизации."
        };
    }
}

public sealed class AuthServiceException : Exception
{
    public bool IsBanned { get; }
    public string? BanReason { get; }
    public DateTimeOffset? BannedUntil { get; }
    public DateTimeOffset? BannedAt { get; }
    public string? BannedByUsername { get; }
    public string? BannedByAvatarUrl { get; }
    public string? BannedByRole { get; }
    public bool IsIpBanned { get; }
    public HttpStatusCode? StatusCode { get; }

    public AuthServiceException(
        string message,
        bool isBanned = false,
        string? banReason = null,
        DateTimeOffset? bannedUntil = null,
        DateTimeOffset? bannedAt = null,
        string? bannedByUsername = null,
        string? bannedByAvatarUrl = null,
        string? bannedByRole = null,
        bool isIpBanned = false,
        HttpStatusCode? statusCode = null) : base(message)
    {
        IsBanned = isBanned;
        BanReason = banReason;
        BannedUntil = bannedUntil;
        BannedAt = bannedAt;
        BannedByUsername = bannedByUsername;
        BannedByAvatarUrl = bannedByAvatarUrl;
        BannedByRole = bannedByRole;
        IsIpBanned = isIpBanned;
        StatusCode = statusCode;
    }
}
