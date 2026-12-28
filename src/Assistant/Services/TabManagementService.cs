using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Assistant.Services;

namespace Assistant.Services;

public sealed class TabManagementService
{
    private const string ProjectUrl = "https://icrccfsuviwyzorakskp.supabase.co";
    private const string PublishableKey = "sb_publishable_or52JpUrzq4doptPEMfuBA_QbBTWWi9";
    private const string FunctionUrl = ProjectUrl + "/functions/v1/admin-tools";
    private const string Bucket = "app-tab-archives";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static HttpRequestMessage CreateRequest(AuthSession session, HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("apikey", PublishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return request;
    }

    private async Task<T> PostAsync<T>(AuthSession session, object payload, CancellationToken ct = default)
    {
        using var request = CreateRequest(session, HttpMethod.Post, FunctionUrl);
        request.Content = JsonContent.Create(payload);
        using var response = await Http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            var message = "Не удалось выполнить операцию с вкладками.";
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var error))
                    message = error.GetString() ?? message;
            }
            catch (JsonException) { }
            throw new InvalidOperationException(message);
        }
        return JsonSerializer.Deserialize<T>(body, JsonOptions)
            ?? throw new InvalidOperationException("Сервер вернул пустой ответ.");
    }

    public async Task<IReadOnlyList<AppTabRecord>> ListAsync(AuthSession session, CancellationToken ct = default)
        => (await PostAsync<AppTabsResponse>(session, new { action = "list_tabs" }, ct)).Tabs;

    public Task<SaveAppTabResponse> SaveAsync(AuthSession session, AppTabRecord tab, CancellationToken ct = default)
        => PostAsync<SaveAppTabResponse>(session, new
        {
            action = "save_tab",
            id = string.IsNullOrWhiteSpace(tab.Id) ? null : tab.Id,
            slug = tab.Slug,
            title = tab.Title,
            icon = tab.Icon,
            icon_path = tab.IconPath,
            description = tab.Description,
            sort_order = tab.SortOrder,
            is_enabled = tab.IsEnabled,
            is_published = tab.IsPublished,
            archive_path = tab.ArchivePath,
            archive_file_name = tab.ArchiveFileName,
            archive_size_bytes = tab.ArchiveSizeBytes,
            archive_version = tab.ArchiveVersion,
            github_url = tab.GithubUrl
        }, ct);

    public Task<AdminActionResult> DeleteAsync(AuthSession session, string id, CancellationToken ct = default)
        => PostAsync<AdminActionResult>(session, new { action = "delete_tab", id }, ct);

    public async Task<string> UploadArchiveAsync(AuthSession session, string tabId, string localPath, CancellationToken ct = default)
    {
        var storedName = $"{Guid.NewGuid():N}.zip";
        var objectPath = $"{tabId}/{storedName}";
        await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var content = new StreamContent(stream, 1024 * 128);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var request = CreateRequest(session, HttpMethod.Post,
            $"{ProjectUrl}/storage/v1/object/{Bucket}/{Uri.EscapeDataString(tabId)}/{storedName}");
        request.Headers.TryAddWithoutValidation("x-upsert", "false");
        request.Content = content;
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var responseBody = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Не удалось загрузить ZIP-архив ({(int)response.StatusCode}).");
        return objectPath;
    }


    public async Task<string> UploadIconAsync(AuthSession session, string tabId, string localPath, CancellationToken ct = default)
    {
        var extension = Path.GetExtension(localPath).ToLowerInvariant();
        var mime = extension switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", _ => throw new InvalidOperationException("Неподдерживаемый формат иконки.") };
        var name = "icon-" + Guid.NewGuid().ToString("N") + extension;
        var objectPath = tabId + "/" + name;
        await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        using var request = CreateRequest(session, HttpMethod.Post, $"{ProjectUrl}/storage/v1/object/{Bucket}/{Uri.EscapeDataString(tabId)}/{name}");
        request.Content = content;
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Не удалось загрузить иконку ({(int)response.StatusCode}).");
        return objectPath;
    }

    public async Task<string> DownloadIconToTempAsync(AuthSession session, string objectPath, CancellationToken ct = default)
    {
        var encoded = string.Join("/", objectPath.Split('/').Select(Uri.EscapeDataString));
        using var request = CreateRequest(session, HttpMethod.Get, $"{ProjectUrl}/storage/v1/object/{Bucket}/{encoded}");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Не удалось загрузить иконку.");
        var local = Path.Combine(Path.GetTempPath(), "assistant-tab-icon-" + Guid.NewGuid().ToString("N") + Path.GetExtension(objectPath));
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var target = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(target, ct);
        return local;
    }

    public async Task DownloadArchiveAsync(AuthSession session, string objectPath, string destinationPath, CancellationToken ct = default)
    {
        var encodedPath = string.Join("/", objectPath.Split('/').Select(Uri.EscapeDataString));
        using var request = CreateRequest(session, HttpMethod.Get,
            $"{ProjectUrl}/storage/v1/object/{Bucket}/{encodedPath}");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("Не удалось скачать архив. Возможно, он больше не опубликован.");
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None,
            1024 * 128, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, ct);
    }
}

public sealed class AppTabsResponse
{
    [System.Text.Json.Serialization.JsonPropertyName("tabs")]
    public List<AppTabRecord> Tabs { get; set; } = [];
}

public sealed class SaveAppTabResponse
{
    [System.Text.Json.Serialization.JsonPropertyName("success")] public bool Success { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("id")] public string Id { get; set; } = "";
}

public sealed class AppTabRecord
{
    [System.Text.Json.Serialization.JsonPropertyName("id")] public string Id { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("slug")] public string Slug { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("title")] public string Title { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("icon")] public string Icon { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("icon_path")] public string? IconPath { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("description")] public string Description { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("github_url")] public string? GithubUrl { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("is_enabled")] public bool IsEnabled { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("is_published")] public bool IsPublished { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("sort_order")] public int SortOrder { get; set; } = 100;
    [System.Text.Json.Serialization.JsonPropertyName("archive_path")] public string? ArchivePath { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("archive_file_name")] public string? ArchiveFileName { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("archive_size_bytes")] public long? ArchiveSizeBytes { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("archive_version")] public int ArchiveVersion { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("updated_at")] public DateTimeOffset? UpdatedAt { get; set; }
    public System.Windows.Media.ImageSource? IconImage { get; set; }
    public string IconGlyph => !string.IsNullOrWhiteSpace(IconPath) ? "" : Icon switch { "package" => "📦", "code" => "⌘", "download" => "↓", "shield" => "◈", _ => Icon };
    public bool HasArchive => !string.IsNullOrWhiteSpace(ArchivePath);
    public string ArchiveSummary => ArchivePath is null ? "Архив не добавлен" :
        $"{ArchiveFileName} · {FormatSize(ArchiveSizeBytes ?? 0)}";
    public string VisibilitySummary => !IsEnabled ? "Отключена" : IsPublished ? "Видна пользователям" : "Скрыта";
    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.##} ГБ",
        >= 1048576 => $"{bytes / 1048576d:0.##} МБ",
        >= 1024 => $"{bytes / 1024d:0.##} КБ",
        _ => $"{bytes} Б"
    };
}
