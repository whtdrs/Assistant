using AngleSharp.Html.Parser;
using AngleSharp.Dom;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assistant;

public enum WindowsBuildGroup
{
    Current = 0,
    Planned = 1,
    Archive = 2
}

public sealed class WindowsBuildDownload
{
    public string Label { get; set; } = "Скачать";
    public string Url { get; set; } = string.Empty;
    public string SectionTitle { get; set; } = string.Empty;
}

public sealed class WindowsBuildInfo
{
    public WindowsBuildGroup Group { get; set; }
    public int SortOrder { get; set; }
    public string Title { get; set; } = string.Empty;
    public string WindowsVersion { get; set; } = string.Empty;
    public string BuildNumber { get; set; } = "—";
    public string Edition { get; set; } = "Pro";
    public string Description { get; set; } = string.Empty;
    public string StatusLabel { get; set; } = string.Empty;
    public string ImageUrl { get; set; } = string.Empty;
    public string DetailsUrl { get; set; } = string.Empty;
    public List<WindowsBuildDownload> Downloads { get; set; } = [];
    public bool HasDownloads => Downloads.Count > 0;
    public bool HasDetails => Uri.TryCreate(DetailsUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}

public sealed class WindowsBuildCatalogService
{
    private const string MainUrl = "https://adderly.top/builds";
    private const string ArchiveUrl = "https://adderly.top/makuos_legacy";
    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _cachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsBuildsCache.json");

    public bool LastLoadWasCached { get; private set; }
    public bool LastLoadUsedFallback { get; private set; }
    public DateTime? LastUpdatedAt { get; private set; }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Assistant-WindowsBuildCatalog/1.0");
        return client;
    }

    public async Task<IReadOnlyList<WindowsBuildInfo>> LoadCachedAsync(CancellationToken cancellationToken)
    {
        var cached = await ReadCacheAsync(cancellationToken);
        LastLoadWasCached = cached.Count > 0;
        LastLoadUsedFallback = false;
        return cached;
    }

    public async Task<IReadOnlyList<WindowsBuildInfo>> LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Fetch both catalogue pages concurrently. Detail pages are intentionally not
            // requested here: they are loaded only when the user opens a particular build.
            var mainTask = Http.GetStringAsync(MainUrl, cancellationToken);
            var archiveTask = Http.GetStringAsync(ArchiveUrl, cancellationToken);
            await Task.WhenAll(mainTask, archiveTask);

            var mainHtml = await mainTask;
            var archiveHtml = await archiveTask;
            var current = ParseListing(mainHtml, WindowsBuildGroup.Current);
            var planned = ParsePlanned(mainHtml);
            var archive = ParseListing(archiveHtml, WindowsBuildGroup.Archive);

            if (current.Count == 0 && archive.Count == 0)
                throw new InvalidDataException("Сайт не вернул список сборок.");

            var result = current.Concat(planned).Concat(archive).ToList();
            LastUpdatedAt = DateTime.Now;
            LastLoadWasCached = false;
            LastLoadUsedFallback = false;
            await SaveCacheAsync(result, cancellationToken);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            var cached = await ReadCacheAsync(cancellationToken);
            if (cached.Count > 0)
            {
                LastLoadWasCached = true;
                LastLoadUsedFallback = false;
                return cached;
            }

            LastLoadWasCached = true;
            LastLoadUsedFallback = true;
            return CreateFallbackCatalog();
        }
    }

    private static List<WindowsBuildInfo> ParseListing(string html, WindowsBuildGroup group)
    {
        var document = new HtmlParser().ParseDocument(html);
        var builds = new List<WindowsBuildInfo>();
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            var href = anchor.GetAttribute("href") ?? string.Empty;
            if (!Uri.TryCreate(new Uri(MainUrl), href, out var uri) ||
                uri.Host != "adderly.top" ||
                !uri.AbsolutePath.StartsWith("/makuos_", StringComparison.OrdinalIgnoreCase) ||
                uri.AbsolutePath.Equals("/makuos_legacy", StringComparison.OrdinalIgnoreCase))
                continue;

            var title = CleanTitle(anchor.TextContent);
            if (title.Length < 4)
                title = CleanTitle(anchor.QuerySelector("img")?.GetAttribute("alt") ?? string.Empty);
            if (!title.StartsWith("MakuOS", StringComparison.OrdinalIgnoreCase))
            {
                var parentText = CleanTitle(anchor.ParentElement?.TextContent ?? string.Empty);
                var match = Regex.Match(parentText, @"MakuOS\s+[^|]{2,70}", RegexOptions.IgnoreCase);
                if (match.Success) title = match.Value.Trim();
            }
            if (!title.StartsWith("MakuOS", StringComparison.OrdinalIgnoreCase))
                continue;

            title = Regex.Replace(title, @"\s*\(Windows.*$", string.Empty, RegexOptions.IgnoreCase).Trim();
            var containerText = CleanTitle(anchor.ParentElement?.TextContent ?? string.Empty);
            var coverImage = FindCardImage(anchor, title, new Uri(MainUrl));
            var version = ExtractVersion(containerText + " " + title);
            var buildNumber = ExtractBuildNumber(containerText);
            var description = ExtractShortDescription(containerText, title);
            if (string.IsNullOrWhiteSpace(description))
                description = group == WindowsBuildGroup.Current
                    ? "Сборка Windows с обновлениями и оптимизациями от Adderly."
                    : "Архивная версия MakuOS от Adderly.";

            builds.Add(new WindowsBuildInfo
            {
                Group = group,
                SortOrder = builds.Count,
                Title = title,
                WindowsVersion = version,
                BuildNumber = buildNumber,
                Edition = title.Contains("Pro", StringComparison.OrdinalIgnoreCase) || containerText.Contains("Pro", StringComparison.OrdinalIgnoreCase)
                    ? "PRO EDITION" : "LITE / MINI",
                Description = description,
                StatusLabel = group == WindowsBuildGroup.Current ? "АКТУАЛЬНАЯ" : "АРХИВ",
                ImageUrl = coverImage,
                DetailsUrl = uri.AbsoluteUri
            });
        }

        return builds.GroupBy(x => x.DetailsUrl, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First()).ToList();
    }

    private static List<WindowsBuildInfo> ParsePlanned(string html)
    {
        var document = new HtmlParser().ParseDocument(html);
        var plannedHeading = document.QuerySelectorAll("h1,h2,h3")
            .FirstOrDefault(x => x.TextContent.Contains("планах на 2027", StringComparison.OrdinalIgnoreCase));
        if (plannedHeading is null)
            return CreateFallbackCatalog().Where(x => x.Group == WindowsBuildGroup.Planned).ToList();

        var builds = new List<WindowsBuildInfo>();
        var after = false;
        foreach (var heading in document.QuerySelectorAll("h1,h2,h3"))
        {
            if (ReferenceEquals(heading, plannedHeading))
            {
                after = true;
                continue;
            }
            if (!after)
                continue;
            if (heading.TextContent.Contains("архив", StringComparison.OrdinalIgnoreCase))
                break;
            var title = CleanTitle(heading.TextContent);
            if (!title.StartsWith("MakuOS", StringComparison.OrdinalIgnoreCase))
                continue;

            var description = CleanTitle(heading.NextElementSibling?.TextContent ?? heading.ParentElement?.TextContent ?? string.Empty);
            description = description.Replace(title, string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            builds.Add(new WindowsBuildInfo
            {
                Group = WindowsBuildGroup.Planned,
                SortOrder = builds.Count,
                Title = title,
                WindowsVersion = ExtractVersion(title + " " + description),
                BuildNumber = "Будет объявлена",
                Edition = title.Contains("Lite", StringComparison.OrdinalIgnoreCase) ? "LITE" : "WINDOWS",
                Description = string.IsNullOrWhiteSpace(description)
                    ? "Запланированная сборка. Подробности появятся после публикации."
                    : Limit(description, 210),
                StatusLabel = "СКОРО",
                ImageUrl = FindCardImage(heading, title, new Uri(MainUrl)),
                DetailsUrl = string.Empty
            });
        }

        return builds.Count > 0
            ? builds
            : CreateFallbackCatalog().Where(x => x.Group == WindowsBuildGroup.Planned).ToList();
    }

    private static string FindCardImage(IElement element, string title, Uri pageUri)
    {
        static string ReadSource(IElement image)
        {
            foreach (var attribute in new[] { "data-src", "data-lazy-src", "data-original", "data-original-src", "src" })
            {
                var value = image.GetAttribute(attribute);
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }

            var srcSet = image.GetAttribute("srcset") ?? image.GetAttribute("data-srcset");
            if (!string.IsNullOrWhiteSpace(srcSet))
            {
                var first = srcSet.Split(',')
                    .Select(x => x.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
                    .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
                if (!string.IsNullOrWhiteSpace(first))
                    return first;
            }

            return string.Empty;
        }

        // Walk from the title/link to the nearest card-like ancestor. This avoids
        // accidentally taking the first image from a whole section containing several cards.
        var ancestors = new List<IElement>();
        var current = element;
        for (var depth = 0; current is not null && depth < 8; depth++, current = current.ParentElement)
            ancestors.Add(current);

        foreach (var ancestor in ancestors)
        {
            var images = ancestor.QuerySelectorAll("img").ToList();
            if (images.Count == 0)
                continue;

            var exact = images.FirstOrDefault(image =>
            {
                var alt = CleanTitle(image.GetAttribute("alt") ?? string.Empty);
                return alt.Length > 0 &&
                    (alt.Contains(CleanTitle(title), StringComparison.OrdinalIgnoreCase) ||
                     CleanTitle(title).Contains(alt, StringComparison.OrdinalIgnoreCase));
            });

            var candidates = exact is not null
                ? new[] { exact }.Concat(images.Where(x => !ReferenceEquals(x, exact)))
                : images;

            foreach (var image in candidates)
            {
                var source = ReadSource(image);
                if (string.IsNullOrWhiteSpace(source) ||
                    source.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                    source.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (Uri.TryCreate(pageUri, source, out var imageUri) &&
                    imageUri.Scheme == Uri.UriSchemeHttps)
                    return imageUri.AbsoluteUri;
            }

            // Stop at the first ancestor that actually contains card imagery.
            // Moving farther up risks borrowing a neighboring build's cover.
            if (images.Count > 0)
                break;
        }

        // Some cards use CSS background images instead of img elements.
        foreach (var ancestor in ancestors)
        {
            var style = ancestor.GetAttribute("style") ?? string.Empty;
            var match = Regex.Match(style, @"background-image\s*:\s*url\(['""]?(?<url>[^'"")]+)", RegexOptions.IgnoreCase);
            if (match.Success && Uri.TryCreate(pageUri, match.Groups["url"].Value.Trim(), out var backgroundUri) &&
                backgroundUri.Scheme == Uri.UriSchemeHttps)
                return backgroundUri.AbsoluteUri;
        }

        return string.Empty;
    }

    private static async Task EnrichFromDetailsAsync(WindowsBuildInfo build, CancellationToken token)
    {
        var html = await Http.GetStringAsync(build.DetailsUrl, token);
        var document = new HtmlParser().ParseDocument(html);
        var heading = document.QuerySelector("h1");
        if (!string.IsNullOrWhiteSpace(heading?.TextContent))
            build.Title = CleanTitle(heading.TextContent);

        // Detail pages primarily contain gallery screenshots. Never use those as catalogue covers.
        // Prefer the cover explicitly exposed through social preview metadata, and keep the
        // listing-card image when it was already found on /builds or /makuos_legacy.
        if (string.IsNullOrWhiteSpace(build.ImageUrl))
        {
            var image = document.QuerySelector("meta[property='og:image']")?.GetAttribute("content")
                ?? document.QuerySelector("meta[name='twitter:image']")?.GetAttribute("content");
            if (!string.IsNullOrWhiteSpace(image)
                && Uri.TryCreate(new Uri(build.DetailsUrl), image, out var imageUri)
                && imageUri.Scheme == Uri.UriSchemeHttps
                && imageUri.Host.Equals("adderly.top", StringComparison.OrdinalIgnoreCase))
            {
                build.ImageUrl = imageUri.AbsoluteUri;
            }
        }

        var bodyText = CleanTitle(document.Body?.TextContent ?? string.Empty);
        var version = ExtractVersion(bodyText);
        if (!string.IsNullOrWhiteSpace(version))
            build.WindowsVersion = version;
        var buildNumber = ExtractBuildNumber(bodyText);
        if (buildNumber != "—")
            build.BuildNumber = buildNumber;

        if (bodyText.Contains("Pro редакция", StringComparison.OrdinalIgnoreCase))
            build.Edition = "PRO EDITION";

        var description = document.QuerySelectorAll("p")
            .Select(x => CleanTitle(x.TextContent))
            .FirstOrDefault(x => x.Length is > 35 and < 260 &&
                !x.Contains("©", StringComparison.OrdinalIgnoreCase) &&
                !x.Contains("поддерж", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(description))
            build.Description = Limit(description, 210);

        var downloads = new List<WindowsBuildDownload>();
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            var href = anchor.GetAttribute("href") ?? string.Empty;
            if (!Uri.TryCreate(new Uri(build.DetailsUrl), href, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps)
                continue;

            var label = GetDownloadLabel(uri, CleanTitle($"{anchor.TextContent} {anchor.GetAttribute("aria-label")} {anchor.GetAttribute("title")} {anchor.QuerySelector("img")?.GetAttribute("alt")}"));
            if (label is not null)
                downloads.Add(new WindowsBuildDownload { Label = label, Url = uri.AbsoluteUri });
        }

        build.Downloads = downloads
            .GroupBy(x => x.Url, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First()).ToList();
    }

    private static string? GetDownloadLabel(Uri uri, string anchorText)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("pixeldrain")) return "Скачать с PixelDrain";
        if (host.Contains("mediafire")) return "Скачать с MediaFire";
        if (host.Contains("mega.nz") || host.Contains("mega.co.nz")) return "Скачать с MEGA";
        if (host is "drive.google.com" or "docs.google.com" ||
            host.EndsWith(".googleusercontent.com", StringComparison.OrdinalIgnoreCase))
            return "Скачать с Google Drive";

        if (anchorText.Contains("скачать", StringComparison.OrdinalIgnoreCase) ||
            anchorText.Contains("download", StringComparison.OrdinalIgnoreCase))
        {
            var displayHost = host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
            return "Скачать с " + displayHost;
        }

        return null;
    }

    private async Task SaveCacheAsync(List<WindowsBuildInfo> builds, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(_cachePath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = _cachePath + ".tmp";
        var json = JsonSerializer.Serialize(builds, JsonOptions);
        await File.WriteAllTextAsync(temporaryPath, json, token);
        File.Move(temporaryPath, _cachePath, true);
    }

    private async Task<List<WindowsBuildInfo>> ReadCacheAsync(CancellationToken token)
    {
        try
        {
            if (!File.Exists(_cachePath))
                return [];
            var json = await File.ReadAllTextAsync(_cachePath, token);
            LastUpdatedAt = File.GetLastWriteTime(_cachePath);
            return JsonSerializer.Deserialize<List<WindowsBuildInfo>>(json) ?? [];
        }
        catch { return []; }
    }

    private static string CleanTitle(string value) =>
        Regex.Replace(value ?? string.Empty, @"\s+", " ").Trim();

    private static string ExtractVersion(string value)
    {
        var match = Regex.Match(value, @"Windows\s+\d+(?:\.\d+)?\s+[A-Za-z0-9.]+", RegexOptions.IgnoreCase);
        return match.Success ? match.Value : string.Empty;
    }

    private static string ExtractBuildNumber(string value)
    {
        var match = Regex.Match(value, @"\b\d{4,}\.\d+\b");
        return match.Success ? match.Value : "—";
    }

    private static string ExtractShortDescription(string value, string title)
    {
        var text = value.Replace(title, string.Empty, StringComparison.OrdinalIgnoreCase);
        text = Regex.Replace(text, @"Windows\s+\d+[^.]{0,40}", string.Empty, RegexOptions.IgnoreCase);
        return Limit(text.Trim(' ', '.', '-', '—'), 210);
    }

    private static string Limit(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)].TrimEnd() + "…";

    private static List<WindowsBuildInfo> CreateFallbackCatalog()
    {
        var result = new List<WindowsBuildInfo>();
        void Add(WindowsBuildGroup group, string title, string version, string build, string edition, string description, string slug, string status)
        {
            result.Add(new WindowsBuildInfo
            {
                Group = group, SortOrder = result.Count(x => x.Group == group),
                Title = title, WindowsVersion = version, BuildNumber = build,
                Edition = edition, Description = description, StatusLabel = status,
                DetailsUrl = string.IsNullOrWhiteSpace(slug) ? string.Empty : "https://adderly.top/" + slug
            });
        }

        Add(WindowsBuildGroup.Current, "MakuOS 11 Pro 25H2", "Windows 11 25H2", "26200.9445", "PRO EDITION",
            "Актуальная сборка Windows 11 с обновлениями и оптимизацией для современных ПК.", "makuos_11_25H2", "АКТУАЛЬНАЯ");
        Add(WindowsBuildGroup.Current, "MakuOS 10 Pro 22H2", "Windows 10 22H2", "19045.2965", "PRO EDITION",
            "Сборка Windows 10 с обновлениями и оптимизациями от Adderly.", "makuos_10_22H2", "АКТУАЛЬНАЯ");

        Add(WindowsBuildGroup.Planned, "MakuOS 10 1809", "Windows 10 1809", "Будет объявлена", "WINDOWS",
            "Сборка на основе Windows 10 1809 со всеми обновлениями и улучшениями.", "", "СКОРО");
        Add(WindowsBuildGroup.Planned, "MakuOS 11 22H2", "Windows 11 22H2", "Будет объявлена", "WINDOWS",
            "Сборка на основе Windows 11 22H2 с финальными для неё обновлениями.", "", "СКОРО");
        Add(WindowsBuildGroup.Planned, "MakuOS 10 Lite 1809", "Windows 10 1809", "Будет объявлена", "LITE",
            "Облегчённая сборка для слабых ПК; также планируется 32-битная версия.", "", "СКОРО");
        Add(WindowsBuildGroup.Planned, "MakuOS 10 Lite 21H2", "Windows 10 21H2", "Будет объявлена", "LITE",
            "Облегчённая сборка на основе Windows 10 для повседневного использования.", "", "СКОРО");
        Add(WindowsBuildGroup.Planned, "MakuOS 11 Lite 22H2", "Windows 11 22H2", "Будет объявлена", "LITE",
            "Облегчённая сборка на основе Windows 11.", "", "СКОРО");

        Add(WindowsBuildGroup.Archive, "MakuOS 11 Pro 24H2", "Windows 11 24H2", "26100.7015", "PRO EDITION",
            "Архивная Pro-сборка Windows 11 24H2.", "makuos_11", "АРХИВ");
        Add(WindowsBuildGroup.Archive, "MakuOS 10 Pro 22H2", "Windows 10 22H2", "19045.6456", "PRO EDITION",
            "Архивная Pro-сборка Windows 10 22H2.", "makuos_10", "АРХИВ");
        Add(WindowsBuildGroup.Archive, "MakuOS 11 Lite 22H2 V2", "Windows 11 22H2", "22621.1702", "LITE",
            "Облегчённая сборка для слабых ПК.", "makuos_11_Lite", "АРХИВ");
        Add(WindowsBuildGroup.Archive, "MakuOS 10 Mini 22H2 V2", "Windows 10 22H2", "19045.6456", "MINI",
            "Мини-сборка Windows 10 для старых компьютеров.", "makuos_mini", "АРХИВ");
        Add(WindowsBuildGroup.Archive, "MakuOS 10 Lite 1809", "Windows 10 1809", "17763.6414", "LITE",
            "Облегчённая Windows 10 1809.", "makuos_10_Lite", "АРХИВ");
        Add(WindowsBuildGroup.Archive, "MakuOS 11 24H2 LTSC", "Windows 11 24H2", "26100.1742", "LTSC",
            "Сборка на основе Windows 11 LTSC.", "makuos_11_ltsc", "АРХИВ");
        Add(WindowsBuildGroup.Archive, "MakuOS 10 21H2 LTSC", "Windows 10 21H2", "19044.1288", "LTSC",
            "Сборка на основе Windows 10 LTSC.", "makuos_10_ltsc", "АРХИВ");
        Add(WindowsBuildGroup.Archive, "MakuOS 8.1", "Windows 8.1", "—", "LEGACY",
            "Старая архивная сборка Windows 8.1.", "makuos_8", "АРХИВ");
        Add(WindowsBuildGroup.Archive, "MakuOS 7", "Windows 7", "—", "LEGACY",
            "Старая архивная сборка Windows 7.", "makuos_7", "АРХИВ");
        return result;
    }
}
