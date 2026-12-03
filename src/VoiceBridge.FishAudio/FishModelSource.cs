using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VoiceBridge.Core;

namespace VoiceBridge.FishAudio;

/// <summary>
/// Reads the Fish TTS model list from the official documentation. Fish has no
/// TTS-engine listing endpoint (GET /model is the user voice library), so the
/// OpenAPI model enum, the pricing table and the deprecation page are merged:
/// the pricing page is the offered catalog, the enum is what the API accepts,
/// and the deprecation page hides retired ids.
/// </summary>
public static class FishModelSource
{
    public const string OpenApiUrl = "https://docs.fish.audio/api-reference/openapi.json";
    public const string PricingUrl = "https://docs.fish.audio/developer-guide/models-pricing/pricing-and-rate-limits.md";
    public const string DeprecationsUrl = "https://docs.fish.audio/developer-guide/models-pricing/deprecations.md";

    private const int MaxOpenApiBytes = 8 * 1024 * 1024;
    private const int MaxMarkdownBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    public static async Task<FishModelSnapshot?> FetchAsync(
        HttpClient http, FishModelSnapshot? previous, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        var openApiTask = TryFetchTextAsync(http, OpenApiUrl, "application/json", MaxOpenApiBytes, token);
        var pricingTask = TryFetchTextAsync(http, PricingUrl, "text/markdown", MaxMarkdownBytes, token);
        var retiredTask = TryFetchTextAsync(http, DeprecationsUrl, "text/markdown", MaxMarkdownBytes, token);
        await Task.WhenAll(openApiTask, pricingTask, retiredTask).ConfigureAwait(false);

        var openApiText = await openApiTask.ConfigureAwait(false);
        var pricingText = await pricingTask.ConfigureAwait(false);
        var retiredText = await retiredTask.ConfigureAwait(false);
        if (openApiText is null && pricingText is null)
            return null;

        var openApiIds = openApiText is null ? [] : ParseOpenApiModels(openApiText);
        var pricingIds = pricingText is null ? [] : ParsePricingModels(pricingText);
        if (openApiIds.Length == 0 && pricingIds.Length == 0)
            return null;

        var retiredIds = retiredText is null ? [] : ParseDeprecatedModels(retiredText);
        if (retiredIds.Length == 0)
            retiredIds = DistinctOrdered(FishModelCatalog.Deprecated.Concat(previous?.Retired ?? []));
        return Merge(openApiIds, pricingIds, retiredIds, previous, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// The pricing table is the current offer; the OpenAPI enum lags and may omit
    /// a free model. Retired ids are removed from the offer. Built-in deprecated
    /// ids and ids accepted by an earlier refresh stay acceptable so settings saved
    /// by older builds keep working; the deprecation page's ASR ids do not.
    /// </summary>
    public static FishModelSnapshot? Merge(
        IReadOnlyCollection<string> openApiIds,
        IReadOnlyCollection<string> pricingIds,
        IReadOnlyCollection<string> retiredIds,
        FishModelSnapshot? previous,
        DateTimeOffset fetchedAt)
    {
        var openIds = DistinctOrdered(openApiIds);
        var priceIds = DistinctOrdered(pricingIds);
        var retired = DistinctOrdered(retiredIds);
        var retiredSet = retired.ToHashSet(StringComparer.Ordinal);
        var source = priceIds.Length > 0 ? priceIds : openIds.Concat(FishModelCatalog.DefaultIds).ToArray();
        var offered = DistinctOrdered(source).Where(id => !retiredSet.Contains(id)).ToArray();
        if (offered.Length == 0 && priceIds.Length > 0)
            offered = DistinctOrdered(openIds.Concat(FishModelCatalog.DefaultIds)).Where(id => !retiredSet.Contains(id)).ToArray();
        if (offered.Length == 0)
            return null;
        var accepted = DistinctOrdered(openIds.Concat(priceIds)
            .Concat(previous?.Accepted ?? []).Concat(FishModelCatalog.DefaultIds).Concat(FishModelCatalog.Deprecated));
        return FishModelCatalog.Build(offered, accepted, retired, fetchedAt);
    }

    /// <summary>Reads the enum of the <c>model</c> header on <c>POST /v1/tts</c>.</summary>
    public static string[] ParseOpenApiModels(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("paths", out var paths) ||
                !paths.TryGetProperty("/v1/tts", out var tts) ||
                !tts.TryGetProperty("post", out var post) ||
                !post.TryGetProperty("parameters", out var parameters) ||
                parameters.ValueKind != JsonValueKind.Array)
                return [];
            foreach (var parameter in parameters.EnumerateArray())
            {
                if (parameter.ValueKind != JsonValueKind.Object ||
                    !parameter.TryGetProperty("name", out var name) ||
                    name.ValueKind != JsonValueKind.String ||
                    !string.Equals(name.GetString(), "model", StringComparison.Ordinal) ||
                    !parameter.TryGetProperty("schema", out var schema) ||
                    !schema.TryGetProperty("enum", out var values) ||
                    values.ValueKind != JsonValueKind.Array)
                    continue;
                var result = new List<string>();
                foreach (var item in values.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String &&
                        FishModelCatalog.NormalizeId(item.GetString()) is { } id)
                        result.Add(id);
                }
                return DistinctOrdered(result);
            }
            return [];
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>Reads the TTS rows of the official pricing table.</summary>
    public static string[] ParsePricingModels(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return [];
        var lines = SplitLines(markdown);
        var start = Array.FindIndex(lines, line =>
        {
            var value = line.TrimStart();
            return value.StartsWith("###", StringComparison.Ordinal) &&
                   value.Contains("Text-to-Speech", StringComparison.OrdinalIgnoreCase);
        });
        if (start < 0)
            return [];
        var result = new List<string>();
        for (var index = start + 1; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.StartsWith("###", StringComparison.Ordinal) ||
                line.StartsWith("## ", StringComparison.Ordinal) ||
                line.StartsWith("# ", StringComparison.Ordinal))
                break;
            if (!line.StartsWith("|", StringComparison.Ordinal))
                continue;
            var cells = SplitRow(line);
            if (cells.Count == 0)
                continue;
            var first = cells[0].Trim();
            if (first.Length == 0 || first.StartsWith("-", StringComparison.Ordinal) ||
                first.Contains("Model Name", StringComparison.OrdinalIgnoreCase))
                continue;
            var match = Backtick.Match(first);
            if (match.Success && FishModelCatalog.NormalizeId(match.Groups[1].Value) is { } id)
                result.Add(id);
        }
        return DistinctOrdered(result);
    }

    /// <summary>Reads the ids under the "Deprecated Models" heading.</summary>
    public static string[] ParseDeprecatedModels(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return [];
        var lines = SplitLines(markdown);
        var start = Array.FindIndex(lines, line =>
        {
            var value = line.Trim();
            return value.StartsWith("##", StringComparison.Ordinal) &&
                   value.Contains("Deprecated", StringComparison.OrdinalIgnoreCase);
        });
        if (start < 0)
            return [];
        var result = new List<string>();
        for (var index = start + 1; index < lines.Length; index++)
        {
            var value = lines[index].TrimStart();
            if (value.StartsWith("## ", StringComparison.Ordinal) || value.StartsWith("# ", StringComparison.Ordinal))
                break;
            // Only entries of the list itself count. A following note may
            // recommend a current model, which must not be hidden.
            var isBullet = value.Length > 1 && value[0] is '*' or '-' or '+' && char.IsWhiteSpace(value[1]);
            var isTableRow = value.StartsWith("|", StringComparison.Ordinal);
            if ((isBullet || isTableRow) && FirstIdentifier(value) is { } id)
                result.Add(id);
        }
        return DistinctOrdered(result);
    }

    private static async Task<string?> TryFetchTextAsync(
        HttpClient http, string url, string accept, int maxBytes, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Absolute));
            request.Headers.Accept.ParseAdd(accept);
            request.Headers.UserAgent.ParseAdd("WeChatVoiceBridge/1.9");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(RequestTimeout);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
                return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(), timeout.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (buffer.Length + read > maxBytes)
                    return null;
                buffer.Write(chunk, 0, read);
            }
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    private static string[] DistinctOrdered(IEnumerable<string>? ids)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids ?? [])
        {
            if (FishModelCatalog.NormalizeId(id) is not { } value || !seen.Add(value))
                continue;
            result.Add(value);
        }
        return result.ToArray();
    }

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    private static List<string> SplitRow(string line)
    {
        var cells = new List<string>();
        var builder = new StringBuilder();
        var escaped = false;
        foreach (var character in line)
        {
            if (escaped)
            {
                builder.Append(character);
                escaped = false;
                continue;
            }
            if (character == '\\')
            {
                builder.Append(character);
                escaped = true;
                continue;
            }
            if (character == '|')
            {
                cells.Add(builder.ToString());
                builder.Clear();
                continue;
            }
            builder.Append(character);
        }
        cells.Add(builder.ToString());
        if (cells.Count > 0 && cells[0].Trim().Length == 0)
            cells.RemoveAt(0);
        if (cells.Count > 0 && cells[^1].Trim().Length == 0)
            cells.RemoveAt(cells.Count - 1);
        return cells;
    }

    /// <summary>
    /// The first model a deprecation line names. A bullet names the retired model
    /// first; replacement models later in the sentence must not be hidden too.
    /// </summary>
    private static string? FirstIdentifier(string line)
    {
        var bold = Bold.Match(line);
        var tick = Backtick.Match(line);
        var match = bold.Success && (!tick.Success || bold.Index <= tick.Index)
            ? bold
            : tick.Success ? tick : null;
        return match is null ? null : FishModelCatalog.NormalizeId(match.Groups[1].Value);
    }

    private static readonly System.Text.RegularExpressions.Regex Backtick =
        new("`([^`\\s]+)`", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex Bold =
        new(@"\*\*([A-Za-z0-9][A-Za-z0-9._-]*)\*\*", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}

/// <summary>The on-disk form of the last successful catalog refresh.</summary>
public static class FishModelCache
{
    public const int Schema = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WeChatVoiceBridge", "fish-models.json");

    public static FishModelSnapshot? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var entry = JsonSerializer.Deserialize<FishModelCacheEntry>(File.ReadAllText(path), Json);
            if (entry is null || entry.Schema != Schema ||
                entry.Offered is null || entry.Accepted is null || entry.Retired is null)
                return null;
            if (entry.Offered.Length is 0 or > 64 || entry.Accepted.Length > 256 || entry.Retired.Length > 256)
                return null;
            return FishModelCatalog.Build(entry.Offered, entry.Accepted, entry.Retired, entry.FetchedAt);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public static void Write(string path, FishModelSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full) ?? ".";
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "." + Path.GetFileName(full) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var entry = new FishModelCacheEntry(Schema, snapshot.FetchedAt,
                snapshot.Offered.Select(item => item.Id).ToArray(), snapshot.Accepted.ToArray(), snapshot.Retired.ToArray());
            File.WriteAllText(temporary, JsonSerializer.Serialize(entry, Json), new UTF8Encoding(false));
            File.Move(temporary, full, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record FishModelCacheEntry(
        int Schema, DateTimeOffset FetchedAt, string[]? Offered, string[]? Accepted, string[]? Retired);
}

/// <summary>Loads the cached catalog at startup and refreshes it in the background.</summary>
public static class FishModelRefresh
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static string CacheFile => FishModelCache.DefaultPath;

    /// <summary>Applies the last successful cache, if it is still valid. Never throws.</summary>
    public static bool Load()
    {
        var snapshot = FishModelCache.TryRead(CacheFile);
        if (snapshot is null)
            return false;
        FishModelCatalog.Apply(snapshot);
        return true;
    }

    /// <summary>
    /// Refreshes only when the current catalog is older than <paramref name="maxAge"/>.
    /// Failures, offline runs and a concurrent refresh all leave the current catalog
    /// untouched, so the picker always has a usable list.
    /// </summary>
    public static async Task<bool> RefreshIfStaleAsync(HttpClient http, TimeSpan maxAge, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (!NeedsRefresh(maxAge))
            return false;
        if (!await Gate.WaitAsync(0, token).ConfigureAwait(false))
            return false;
        try
        {
            if (!NeedsRefresh(maxAge))
                return false;
            var snapshot = await FishModelSource.FetchAsync(http, FishModelCatalog.Snapshot, token).ConfigureAwait(false);
            if (snapshot is null)
                return false;
            FishModelCatalog.Apply(snapshot);
            try { FishModelCache.Write(CacheFile, snapshot); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static bool NeedsRefresh(TimeSpan maxAge)
    {
        var fetchedAt = FishModelCatalog.Snapshot.FetchedAt;
        return fetchedAt == DateTimeOffset.MinValue || maxAge <= TimeSpan.Zero ||
               DateTimeOffset.UtcNow - fetchedAt >= maxAge;
    }
}
