using System.Net.Http;
using System.Text.Json;

namespace BarsTune.Services;

public sealed record UpdateInfo(Version Version, string Tag, string Url, string Name);

/// <summary>
/// Проверка последней версии на GitHub. Только чтение публичного API:
/// ничего не скачивает и не устанавливает.
/// </summary>
public sealed class UpdateService
{
    private const string LatestReleaseUrl =
        "https://api.github.com/repos/Bars2282016/BarsTune/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    public async Task<UpdateInfo?> GetLatestAsync(string currentVersion, CancellationToken ct = default)
    {
        try
        {
            using var response = await Http.GetAsync(LatestReleaseUrl, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = document.RootElement;

            if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean())
                return null;
            if (root.TryGetProperty("prerelease", out var prerelease) && prerelease.GetBoolean())
                return null;

            var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() : null;
            var url = root.TryGetProperty("html_url", out var urlElement) ? urlElement.GetString() : null;
            var name = root.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;

            return FindNewer(currentVersion, tag, url, name);
        }
        catch
        {
            // нет сети, таймаут, лимит API — молча пропускаем проверку
            return null;
        }
    }

    /// <summary>Сравнение версий и проверка, что ссылка ведёт в наш репозиторий.</summary>
    public static UpdateInfo? FindNewer(
        string currentVersion,
        string? tagName,
        string? htmlUrl,
        string? name)
    {
        if (string.IsNullOrWhiteSpace(tagName) || string.IsNullOrWhiteSpace(htmlUrl))
            return null;

        var tag = tagName.Trim();
        if (tag.StartsWith('v') || tag.StartsWith('V'))
            tag = tag[1..];

        if (!Version.TryParse(tag, out var version) ||
            !Version.TryParse(currentVersion, out var current))
            return null;

        if (version <= current)
            return null;

        if (!Uri.TryCreate(htmlUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith("/Bars2282016/BarsTune/", StringComparison.OrdinalIgnoreCase))
            return null;

        return new UpdateInfo(version, tagName, htmlUrl, name ?? tagName);
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "BarsTune/" + (typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "1.0"));
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
