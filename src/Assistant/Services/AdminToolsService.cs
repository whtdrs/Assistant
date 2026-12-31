using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assistant.Services;

public sealed class AdminToolsService
{
    private const string FunctionUrl = "https://icrccfsuviwyzorakskp.supabase.co/functions/v1/admin-tools";
    private const string PublishableKey = "sb_publishable_or52JpUrzq4doptPEMfuBA_QbBTWWi9";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private async Task<T> PostAsync<T>(AuthSession session, object payload, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, FunctionUrl);
        request.Headers.TryAddWithoutValidation("apikey", PublishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Content = JsonContent.Create(payload);
        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string message = "Не удалось выполнить административный запрос.";
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("error", out var error))
                    message = error.GetString() ?? message;
            }
            catch (JsonException) { }
            throw new InvalidOperationException(message);
        }
        return JsonSerializer.Deserialize<T>(body, JsonOptions)
            ?? throw new InvalidOperationException("Сервер вернул пустой ответ.");
    }

    public Task<AdminAccessResult> GetAccessAsync(AuthSession session, CancellationToken ct = default)
        => PostAsync<AdminAccessResult>(session, new { action = "get_my_access" }, ct);
    public Task<AdminRolesResult> ListRolesAsync(AuthSession session, CancellationToken ct = default)
        => PostAsync<AdminRolesResult>(session, new { action = "list_roles" }, ct);
    public Task<AdminActionResult> SaveRoleAsync(AuthSession session, string? roleKey, string displayName,
        string description, Dictionary<string, bool> permissions, CancellationToken ct = default)
        => PostAsync<AdminActionResult>(session, new {
            action = "save_role", role_key = roleKey, display_name = displayName,
            description, permissions
        }, ct);
    public Task<AdminActionResult> DeleteRoleAsync(AuthSession session, string roleKey, CancellationToken ct = default)
        => PostAsync<AdminActionResult>(session, new { action = "delete_role", role_key = roleKey }, ct);
    public Task<AdminUsersResult> ListUsersAsync(AuthSession session, CancellationToken ct = default)
        => PostAsync<AdminUsersResult>(session, new { action = "list_users" }, ct);
    public Task<AdminLogsResult> ListLogsAsync(AuthSession session, CancellationToken ct = default)
        => PostAsync<AdminLogsResult>(session, new { action = "list_logs" }, ct);
    public Task<AdminRequestsResult> ListRequestsAsync(AuthSession session, CancellationToken ct = default)
        => PostAsync<AdminRequestsResult>(session, new { action = "list_reset_requests" }, ct);
    public Task<AdminActionResult> SetRoleAsync(AuthSession session, string userId, string role, CancellationToken ct = default)
        => PostAsync<AdminActionResult>(session, new { action = "set_role", user_id = userId, role }, ct);
    public Task<AdminActionResult> SetBanAsync(AuthSession session, string userId, bool banned,
        string? reason, int? durationDays = null, bool blockIp = false, CancellationToken ct = default)
        => PostAsync<AdminActionResult>(session, new {
            action = "set_ban", user_id = userId, banned, reason,
            duration_days = durationDays, block_ip = blockIp
        }, ct);
    public Task<AdminActionResult> ReviewRequestAsync(AuthSession session, string requestId, string status, string? note, CancellationToken ct = default)
        => PostAsync<AdminActionResult>(session, new { action = "review_reset_request", request_id = requestId, status, note }, ct);
    public Task<IssueTemporaryPasswordResult> IssueTemporaryPasswordAsync(AuthSession session, string requestId, CancellationToken ct = default)
        => PostAsync<IssueTemporaryPasswordResult>(session, new { action = "issue_temporary_password", request_id = requestId }, ct);
    public Task<HeartbeatResult> HeartbeatAsync(AuthSession session, string sessionId, string appVersion, string deviceName, CancellationToken ct = default)
        => PostAsync<HeartbeatResult>(session, new { action = "heartbeat", session_id = sessionId, app_version = appVersion, device_name = deviceName }, ct);
}

public sealed class AdminAccessResult
{
    [JsonPropertyName("user_id")] public string UserId { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("is_banned")] public bool IsBanned { get; set; }
    [JsonPropertyName("permissions")] public Dictionary<string, bool> Permissions { get; set; } = [];
}
public sealed class AdminRolesResult { [JsonPropertyName("roles")] public List<AdminRoleRow> Roles { get; set; } = []; }
public sealed class AdminRoleRow
{
    [JsonPropertyName("role_key")] public string RoleKey { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("permissions")] public Dictionary<string, bool> Permissions { get; set; } = [];
    [JsonPropertyName("is_system")] public bool IsSystem { get; set; }
}
public sealed class AdminUsersResult { [JsonPropertyName("users")] public List<AdminUserRow> Users { get; set; } = []; }
public sealed class AdminUserRow
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("is_banned")] public bool IsBanned { get; set; }
    [JsonPropertyName("ban_reason")] public string? BanReason { get; set; }
    [JsonPropertyName("banned_at")] public DateTimeOffset? BannedAt { get; set; }
    [JsonPropertyName("banned_until")] public DateTimeOffset? BannedUntil { get; set; }
    [JsonPropertyName("banned_by")] public string? BannedBy { get; set; }
    [JsonPropertyName("banned_by_username")] public string? BannedByUsername { get; set; }
    [JsonPropertyName("banned_by_avatar_url")] public string? BannedByAvatarUrl { get; set; }
    [JsonPropertyName("avatar_url")] public string? AvatarUrl { get; set; }
    [JsonPropertyName("online")] public bool Online { get; set; }
    [JsonPropertyName("last_seen_at")] public DateTimeOffset? LastSeenAt { get; set; }
    [JsonPropertyName("ip_address")] public string? IpAddress { get; set; }
    [JsonPropertyName("app_version")] public string? AppVersion { get; set; }
    [JsonPropertyName("device_name")] public string? DeviceName { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
}
public sealed class AdminLogsResult { [JsonPropertyName("logs")] public List<AdminLogRow> Logs { get; set; } = []; }
public sealed class AdminLogRow
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("actor_user_id")] public string ActorUserId { get; set; } = "";
    [JsonPropertyName("actor_username")] public string ActorUsername { get; set; } = "unknown";
    [JsonPropertyName("actor_avatar_url")] public string? ActorAvatarUrl { get; set; }
    [JsonPropertyName("actor_role")] public string ActorRole { get; set; } = "";
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("target_user_id")] public string? TargetUserId { get; set; }
    [JsonPropertyName("target_username")] public string? TargetUsername { get; set; }
    [JsonPropertyName("ip_address")] public string? IpAddress { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("details")] public JsonElement Details { get; set; }
}
public sealed class AdminRequestsResult { [JsonPropertyName("requests")] public List<AdminRequestRow> Requests { get; set; } = []; }
public sealed class AdminRequestRow
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("avatar_url")] public string? AvatarUrl { get; set; }
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("request_ip")] public string? RequestIp { get; set; }
    [JsonPropertyName("resolution_note")] public string? ResolutionNote { get; set; }
}
public sealed class AdminActionResult { [JsonPropertyName("success")] public bool Success { get; set; } }
public sealed class IssueTemporaryPasswordResult
{
    [JsonPropertyName("success")] public bool Success { get; set; }
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("temporary_password")] public string TemporaryPassword { get; set; } = "";
}
public sealed class HeartbeatResult { [JsonPropertyName("session_id")] public string SessionId { get; set; } = ""; }
