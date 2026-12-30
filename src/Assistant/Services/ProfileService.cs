using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Assistant.Services;

public sealed class ProfileService
{
    private const string ProjectUrl = "https://icrccfsuviwyzorakskp.supabase.co";
    private const string PublishableKey = "sb_publishable_or52JpUrzq4doptPEMfuBA_QbBTWWi9";
    private const long MaximumAvatarBytes = 5 * 1024 * 1024;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public async Task<byte[]?> DownloadAvatarAsync(
        AuthSession session,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(
            HttpMethod.Get,
            $"/storage/v1/object/avatars/{Uri.EscapeDataString(session.UserId)}/avatar",
            session);

        using var response = await Http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = System.Text.Encoding.UTF8.GetString(bytes);
            EnsureSuccess(response.StatusCode, body);
        }

        return bytes;
    }

    public async Task<string?> GetAvatarPathAsync(AuthSession session, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(
            HttpMethod.Get,
            $"/rest/v1/account_profiles?select=avatar_path&user_id=eq.{Uri.EscapeDataString(session.UserId)}",
            session);

        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccess(response.StatusCode, body);

        using var document = JsonDocument.Parse(body);
        var rows = document.RootElement;
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0)
            return null;

        var row = rows[0];
        return row.TryGetProperty("avatar_path", out var path) && path.ValueKind == JsonValueKind.String
            ? path.GetString()
            : null;
    }

    public async Task<string> ChangeUsernameAsync(
        AuthSession session,
        string newUsername,
        CancellationToken cancellationToken = default)
    {
        var normalized = newUsername.Trim().ToLowerInvariant();
        if (normalized.Length is < 3 or > 24 ||
            !normalized.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-'))
        {
            throw new ProfileServiceException("Логин должен содержать от 3 до 24 допустимых символов.");
        }

        using (var request = CreateRequest(
            HttpMethod.Patch,
            $"/rest/v1/account_usernames?user_id=eq.{Uri.EscapeDataString(session.UserId)}",
            session))
        {
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");
            request.Content = JsonContent.Create(new { username = normalized });

            using var response = await Http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.Conflict)
                    throw new ProfileServiceException("Этот ник уже занят.");
                EnsureSuccess(response.StatusCode, body);
            }

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                document.RootElement.GetArrayLength() == 0)
                throw new ProfileServiceException("Не удалось обновить ник аккаунта.");
        }

        try
        {
            using var metadataRequest = CreateRequest(HttpMethod.Put, "/auth/v1/user", session);
            metadataRequest.Content = JsonContent.Create(new { data = new { username = normalized } });
            using var metadataResponse = await Http.SendAsync(metadataRequest, cancellationToken);
            var metadataBody = await metadataResponse.Content.ReadAsStringAsync(cancellationToken);
            EnsureSuccess(metadataResponse.StatusCode, metadataBody);
        }
        catch
        {
            // Keep the database mapping and Auth metadata consistent if Auth rejects the metadata update.
            using var rollback = CreateRequest(
                HttpMethod.Patch,
                $"/rest/v1/account_usernames?user_id=eq.{Uri.EscapeDataString(session.UserId)}",
                session);
            rollback.Content = JsonContent.Create(new { username = session.Username });
            using var rollbackResponse = await Http.SendAsync(rollback, cancellationToken);
            if (!rollbackResponse.IsSuccessStatusCode)
                throw new ProfileServiceException("Ник изменён не полностью. Перезапустите приложение и проверьте профиль.");
            throw;
        }

        return normalized;
    }

    public async Task ChangePasswordAsync(
        AuthSession session,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        if (newPassword.Length is < 10 or > 128)
            throw new ProfileServiceException("Пароль должен содержать от 10 до 128 символов.");

        using var request = new HttpRequestMessage(HttpMethod.Post, ProjectUrl + "/functions/v1/auth");
        request.Headers.TryAddWithoutValidation("apikey", PublishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Content = JsonContent.Create(new { action = "change_password", password = newPassword });

        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccess(response.StatusCode, body);
    }

    public async Task UploadAvatarAsync(
        AuthSession session,
        byte[] imageBytes,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        if (imageBytes.Length == 0 || imageBytes.LongLength > MaximumAvatarBytes)
            throw new ProfileServiceException("Размер аватарки не должен превышать 5 МБ.");

        if (contentType is not ("image/png" or "image/jpeg"))
            throw new ProfileServiceException("Поддерживаются только изображения PNG и JPEG.");

        // Every account has one stable Storage object key. x-upsert replaces the existing
        // object in place, so changing an avatar cannot leave older unused files behind.
        using (var upload = CreateRequest(
            HttpMethod.Put,
            $"/storage/v1/object/avatars/{Uri.EscapeDataString(session.UserId)}/avatar",
            session))
        {
            upload.Headers.TryAddWithoutValidation("x-upsert", "true");
            upload.Content = new ByteArrayContent(imageBytes);
            upload.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

            using var response = await Http.SendAsync(upload, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            EnsureSuccess(response.StatusCode, body);
        }

        using var profile = CreateRequest(
            HttpMethod.Post,
            "/rest/v1/account_profiles?on_conflict=user_id",
            session);
        profile.Headers.TryAddWithoutValidation("Prefer", "resolution=merge-duplicates,return=minimal");
        profile.Content = JsonContent.Create(new
        {
            user_id = session.UserId,
            avatar_path = session.UserId + "/avatar",
            updated_at = DateTimeOffset.UtcNow
        });

        using var profileResponse = await Http.SendAsync(profile, cancellationToken);
        var profileBody = await profileResponse.Content.ReadAsStringAsync(cancellationToken);
        if (!profileResponse.IsSuccessStatusCode)
        {
            using var cleanup = CreateRequest(
                HttpMethod.Delete,
                $"/storage/v1/object/avatars/{Uri.EscapeDataString(session.UserId)}/avatar",
                session);
            using var ignored = await Http.SendAsync(cleanup, cancellationToken);
            EnsureSuccess(profileResponse.StatusCode, profileBody);
        }
    }

    public async Task RemoveAvatarAsync(AuthSession session, CancellationToken cancellationToken = default)
    {
        using (var delete = CreateRequest(
            HttpMethod.Delete,
            $"/storage/v1/object/avatars/{Uri.EscapeDataString(session.UserId)}/avatar",
            session))
        {
            using var response = await Http.SendAsync(delete, cancellationToken);
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                EnsureSuccess(response.StatusCode, body);
            }
        }

        using var update = CreateRequest(
            HttpMethod.Patch,
            $"/rest/v1/account_profiles?user_id=eq.{Uri.EscapeDataString(session.UserId)}",
            session);
        update.Content = JsonContent.Create(new { avatar_path = (string?)null, updated_at = DateTimeOffset.UtcNow });

        using var updateResponse = await Http.SendAsync(update, cancellationToken);
        var updateBody = await updateResponse.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccess(updateResponse.StatusCode, updateBody);
    }

    public static string GetAvatarUrl(string userId, string cacheKey)
        => $"{ProjectUrl}/storage/v1/object/public/avatars/{Uri.EscapeDataString(userId)}/avatar?v={Uri.EscapeDataString(cacheKey)}";

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, AuthSession session)
    {
        var request = new HttpRequestMessage(method, ProjectUrl + path);
        request.Headers.TryAddWithoutValidation("apikey", PublishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return request;
    }

    private static void EnsureSuccess(HttpStatusCode statusCode, string body)
    {
        if ((int)statusCode is >= 200 and < 300)
            return;

        if (statusCode == HttpStatusCode.Unauthorized)
            throw new ProfileServiceException("Сессия истекла. Войдите в аккаунт заново.");
        if (statusCode == HttpStatusCode.Forbidden)
            throw new ProfileServiceException("Недостаточно прав для изменения профиля.");
        if (statusCode == HttpStatusCode.Conflict)
            throw new ProfileServiceException("Этот ник уже занят.");

        throw new ProfileServiceException("Не удалось сохранить изменения профиля. Проверьте подключение и повторите попытку.");
    }
}

public sealed class ProfileServiceException : Exception
{
    public ProfileServiceException(string message) : base(message)
    {
    }
}
