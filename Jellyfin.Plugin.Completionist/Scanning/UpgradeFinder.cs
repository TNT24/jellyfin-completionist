using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Completionist.Scanning;

/// <summary>Where a video file came from, going by its name.</summary>
public enum VideoSource
{
    /// <summary>The name doesn't say.</summary>
    Unknown,

    /// <summary>Re-encoded or captured from a stream.</summary>
    WebRip,

    /// <summary>A stream saved as it was.</summary>
    WebDl,

    /// <summary>From a Blu-ray disc.</summary>
    Disc,
}

/// <summary>A film's disc release according to TMDb.</summary>
/// <param name="Date">Release date (UTC).</param>
/// <param name="Country">Two-letter country code.</param>
/// <param name="SaysBluRay">Whether TMDb's note names Blu-ray. Otherwise it's a disc release of unstated format.</param>
public sealed record DiscRelease(DateTime Date, string Country, bool SaysBluRay);

/// <summary>Decides which films are web copies that could be replaced by a Blu-ray one.</summary>
internal static class UpgradeFinder
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const int TmdbPhysicalRelease = 5;

    // The first Blu-ray films came out in June 2006; an earlier disc release without a note is a DVD or older.
    private static readonly DateTime FirstBluRays = new(2006, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly Regex Disc = new(@"(?<![a-z0-9])(blu[ ._-]?ray|(bd|br)[ ._-]?rip|(uhd[ ._-]?)?bd[ ._-]?remux|uhd[ ._-]?bd|bd(25|50|66|100)|bdmv)(?![a-z0-9])", Options);
    private static readonly Regex Remux = new(@"(?<![a-z0-9])remux(?![a-z0-9])", Options);
    private static readonly Regex WebRip = new(@"(?<![a-z0-9])web[ ._-]?rip(?![a-z0-9])", Options);

    // A bare "WEB" only counts next to a resolution or codec, so "Charlotte's Web" isn't taken for one.
    private static readonly Regex WebDl = new(@"(?<![a-z0-9])(web[ ._-]?dl|(?<=\d{3,4}p[ ._-])web|web(?=[ ._-]([hx][ ._]?26[45]|hevc|avc|av1)))(?![a-z0-9])", Options);

    /// <summary>Works out a file's source from its name, or its folder's name if the file's doesn't say.</summary>
    /// <param name="path">Full path.</param>
    /// <returns>The source.</returns>
    public static VideoSource SourceOf(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return VideoSource.Unknown;
        }

        var source = SourceOfName(Path.GetFileName(path));
        return source != VideoSource.Unknown ? source : SourceOfName(Path.GetFileName(Path.GetDirectoryName(path)));
    }

    /// <summary>Finds the web source of a film, given every copy of it.</summary>
    /// <param name="paths">Paths of all copies.</param>
    /// <returns>A web copy and its source, or null if there's none or a disc copy is there too.</returns>
    public static (string Path, VideoSource Source)? FindWebCopy(IEnumerable<string?> paths)
    {
        var copies = paths.OfType<string>().Select(p => (Path: p, Source: SourceOf(p))).ToList();
        if (copies.Any(c => c.Source == VideoSource.Disc))
        {
            return null;
        }

        var web = copies.Where(c => c.Source is VideoSource.WebDl or VideoSource.WebRip).ToList();
        return web.Count == 0 ? null : web[0];
    }

    /// <summary>
    /// Names a resolution below 1080p. Both sides have to be small: a wide 1080p film is only 800 lines high, and a
    /// 4:3 one only 1440 across.
    /// </summary>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    /// <returns>"720p" or "SD", or null for 1080p and up or when the size isn't known.</returns>
    public static string? LowResolution(int width, int height)
        => width <= 0 || height <= 0 || width >= 1800 || height >= 1000 ? null
            : width >= 1200 || height >= 700 ? "720p"
            : "SD";

    /// <summary>Picks a film's disc release: the earliest noted as Blu-ray, else the earliest that could be one.</summary>
    /// <param name="json">The /movie/{id}/release_dates response.</param>
    /// <param name="now">The current time (UTC). Later releases don't count yet.</param>
    /// <returns>The release, or null if there's none.</returns>
    public static DiscRelease? ParseDiscRelease(string json, DateTime now)
    {
        using var doc = JsonDocument.Parse(json);
        var found = new List<DiscRelease>();
        foreach (var country in Array(doc.RootElement, "results"))
        {
            foreach (var r in Array(country, "release_dates"))
            {
                if (!r.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Number || type.GetInt32() != TmdbPhysicalRelease
                    || !DateTimeOffset.TryParse(Str(r, "release_date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                    || at.UtcDateTime > now)
                {
                    continue;
                }

                var note = Str(r, "note");
                var saysBluRay = Contains(note, "blu-ray", "bluray", "blu ray", "uhd", "4k");
                if (!saysBluRay && (at.UtcDateTime < FirstBluRays || Contains(note, "dvd", "vhs", "laserdisc")))
                {
                    continue;
                }

                found.Add(new DiscRelease(at.UtcDateTime, Str(country, "iso_3166_1"), saysBluRay));
            }
        }

        return found.OrderByDescending(r => r.SaysBluRay).ThenBy(r => r.Date).FirstOrDefault();
    }

    private static VideoSource SourceOfName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return VideoSource.Unknown;
        }

        return Disc.IsMatch(name) ? VideoSource.Disc
            : WebRip.IsMatch(name) ? VideoSource.WebRip
            : WebDl.IsMatch(name) ? VideoSource.WebDl
            : Remux.IsMatch(name) ? VideoSource.Disc
            : VideoSource.Unknown;
    }

    private static bool Contains(string text, params string[] words)
        => words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<JsonElement> Array(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;
}
