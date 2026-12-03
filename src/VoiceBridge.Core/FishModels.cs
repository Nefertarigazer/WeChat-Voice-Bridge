using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace VoiceBridge.Core;

/// <summary>One text-to-speech model the Fish Audio API lists.</summary>
public sealed record FishModelInfo(string Id, string Label, string Note, bool Free, bool Checked);

/// <summary>
/// A validated Fish model catalog. A snapshot is immutable, so the UI thread can
/// read it while a background refresh replaces it.
/// </summary>
public sealed record FishModelSnapshot(
    IReadOnlyList<FishModelInfo> Offered,
    IReadOnlyList<string> Accepted,
    IReadOnlyList<string> Retired,
    DateTimeOffset FetchedAt);

/// <summary>
/// The Fish TTS models currently offered, read from Fish Audio's official
/// documentation. Offline defaults keep the picker usable when the docs cannot
/// be reached; the header validator accepts older saved ids for compatibility.
/// </summary>
public static class FishModelCatalog
{
    /// <summary>The free model used for new Fish services.</summary>
    public const string DefaultModel = "s3-pro-free";

    /// <summary>The five models in the offline fallback (newest first).</summary>
    public static IReadOnlyList<string> DefaultIds { get; } =
        ["s3-pro", "s3-pro-free", "drama-3", "s2.1-pro", "s2-pro"];

    /// <summary>
    /// Models Fish Audio documents as deprecated. They are never offered again,
    /// but saved settings may still contain them and the API can route them.
    /// </summary>
    public static IReadOnlyList<string> Deprecated { get; } =
        ["s1", "s2.1-pro-free", "speech-1.6", "speech-1.5"];

    private static readonly Regex ModelIdPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["s3-pro"] = "S3 Pro",
        ["s3-pro-free"] = "S3 Pro · 免费",
        ["drama-3"] = "Drama 3 · 付费",
        ["s2.1-pro"] = "S2.1 Pro · 付费",
        ["s2-pro"] = "S2 Pro · 付费",
        ["s1"] = "S1 · 付费",
        ["s2.1-pro-free"] = "S2.1 Pro · 免费",
        ["speech-1.6"] = "Speech 1.6 · 付费",
        ["speech-1.5"] = "Speech 1.5 · 付费"
    };

    private static readonly Dictionary<string, string> Notes = new(StringComparer.Ordinal)
    {
        ["s3-pro"] = "推荐，按量付费，需要账户有余额",
        ["s3-pro-free"] = "免费，公平使用限额，不保证延迟",
        ["drama-3"] = "表现力更强的付费模型",
        ["s2.1-pro"] = "上一代模型，按量付费",
        ["s2-pro"] = "上一代模型，按量付费",
        ["s1"] = "已弃用，将在 2026-12-31 停用",
        ["s2.1-pro-free"] = "已被 s3-pro-free 取代，仍按免费计费",
        ["speech-1.6"] = "已停止提供",
        ["speech-1.5"] = "已停止提供"
    };

    private static FishModelSnapshot current = CreateDefault();

    public static FishModelSnapshot Snapshot => Volatile.Read(ref current);

    public static IReadOnlyList<FishModelInfo> Offered => Snapshot.Offered;

    public static IReadOnlyList<string> OfferedIds => Snapshot.Offered.Select(item => item.Id).ToArray();

    public static IReadOnlyList<string> AcceptedIds => Snapshot.Accepted;

    public static IReadOnlyList<string> RetiredIds => Snapshot.Retired;

    /// <summary>
    /// Returns null when the id cannot safely be sent as the Fish model header:
    /// models are short lowercase vendor identifiers, not free-form text.
    /// </summary>
    public static string? NormalizeId(string? id)
    {
        var value = id?.Trim();
        return string.IsNullOrEmpty(value) || !ModelIdPattern.IsMatch(value) ? null : value;
    }

    public static bool IsAccepted(string? id) =>
        NormalizeId(id) is { } value && Snapshot.Accepted.Contains(value, StringComparer.Ordinal);

    /// <summary>The free tier is the id ending in <c>-free</c>, including retired free ids.</summary>
    public static bool IsFree(string? id) =>
        NormalizeId(id) is { } value && value.EndsWith("-free", StringComparison.OrdinalIgnoreCase);

    /// <summary>Free models are checked by default; Drama 3 stays checked as before.</summary>
    public static bool CheckedFor(string id) =>
        IsFree(id) || string.Equals(NormalizeId(id), SpeechModels.FishDrama, StringComparison.Ordinal);

    public static string LabelFor(string id)
    {
        var value = NormalizeId(id) ?? id;
        if (Labels.TryGetValue(value, out var label))
            return label;
        var words = value.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(Word);
        var name = string.Join(' ', words);
        return name.Length == 0 ? value : name + (IsFree(value) ? " · 免费" : " · 付费");
    }

    public static string NoteFor(string id)
    {
        var value = NormalizeId(id) ?? id;
        if (Notes.TryGetValue(value, out var note))
            return note;
        return IsFree(value) ? "免费，公平使用限额" : "按量付费，需要账户有余额";
    }

    /// <summary>
    /// Builds a snapshot from parsed official ids. Retired ids are removed from
    /// the picker but kept in <see cref="FishModelSnapshot.Accepted"/>; a default
    /// free model is added when a source lists only paid models.
    /// </summary>
    public static FishModelSnapshot? Build(
        IEnumerable<string>? offered,
        IEnumerable<string>? accepted,
        IEnumerable<string>? retired,
        DateTimeOffset fetchedAt)
    {
        var retiredIds = NormalizeIds(retired);
        var retiredSet = retiredIds.ToHashSet(StringComparer.Ordinal);
        // The hardcoded retired ids are the safety net: they stay hidden even when
        // the deprecation page cannot be read or still lists a replacement model.
        var hidden = Deprecated.Concat(retiredIds).ToHashSet(StringComparer.Ordinal);
        var offeredIds = NormalizeIds(offered).Where(id => !hidden.Contains(id)).ToArray();
        if (offeredIds.Length == 0)
            return null;
        if (!offeredIds.Any(IsFree) && !hidden.Contains(DefaultModel))
            offeredIds = [DefaultModel, .. offeredIds];
        var offeredOrdered = offeredIds.OrderBy(id => IsFree(id) ? 0 : 1).ToArray();
        var acceptedIds = NormalizeIds(accepted).Concat(offeredOrdered).Concat(DefaultIds).Concat(Deprecated)
            .Distinct(StringComparer.Ordinal).ToArray();
        var models = offeredOrdered
            .Select(id => new FishModelInfo(id, LabelFor(id), NoteFor(id), IsFree(id), CheckedFor(id))).ToArray();
        return new FishModelSnapshot(models, acceptedIds, retiredIds, fetchedAt);
    }

    /// <summary>Installs a successful refresh without dropping ids older settings still use.</summary>
    public static void Apply(FishModelSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Offered.Count == 0)
            throw new ArgumentException("Fish 模型目录不能为空。", nameof(snapshot));
        var accepted = snapshot.Accepted.Concat(snapshot.Offered.Select(item => item.Id)).Concat(Snapshot.Accepted)
            .Distinct(StringComparer.Ordinal).ToArray();
        var offered = snapshot.Offered.OrderBy(item => item.Free ? 0 : 1).ToArray();
        Volatile.Write(ref current, snapshot with { Offered = offered, Accepted = accepted });
    }

    /// <summary>Restores the documented offline defaults; tests and recovery use this.</summary>
    public static void ResetToDefaults() => Volatile.Write(ref current, CreateDefault());

    private static FishModelSnapshot CreateDefault() =>
        Build(DefaultIds, DefaultIds.Concat(Deprecated), Deprecated, DateTimeOffset.MinValue)
        ?? throw new InvalidOperationException("Fish 默认模型目录无效。");

    private static string[] NormalizeIds(IEnumerable<string>? ids)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids ?? [])
        {
            if (NormalizeId(id) is not { } value || !seen.Add(value))
                continue;
            result.Add(value);
        }
        return result.ToArray();
    }

    private static string Word(string part) => part.Length == 0 || !char.IsAsciiLetterLower(part[0])
        ? part
        : char.ToUpperInvariant(part[0]) + part[1..];
}
