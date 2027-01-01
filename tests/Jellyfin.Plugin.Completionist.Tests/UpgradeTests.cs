using System.Text.Json;
using Jellyfin.Plugin.Completionist.Scanning;
using Xunit;

namespace Jellyfin.Plugin.Completionist.Tests;

public class UpgradeTests
{
    private static readonly DateTime Now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("/films/Heat (1995)/Heat.1995.1080p.WEBRip.x264.mkv", "WebRip")]
    [InlineData("/films/Heat (1995)/Heat (1995) WEB-Rip.mkv", "WebRip")]
    [InlineData("/films/Heat (1995)/Heat (1995) [WEBDL-1080p].mkv", "WebDl")]
    [InlineData("/films/Heat (1995)/Heat.1995.2160p.AMZN.WEB-DL.DDP5.1.mkv", "WebDl")]
    [InlineData("/films/Heat (1995)/Heat.1995.1080p.WEB.H264-GRP.mkv", "WebDl")]
    [InlineData("/films/Heat (1995)/Heat.1995.WEB.x265.mkv", "WebDl")]
    [InlineData("/films/Heat (1995)/Heat.1995.1080p.BluRay.x264.mkv", "Disc")]
    [InlineData("/films/Heat (1995)/Heat (1995) Blu-ray.mkv", "Disc")]
    [InlineData("/films/Heat (1995)/Heat.1995.BDRip.mkv", "Disc")]
    [InlineData("/films/Heat (1995)/Heat (1995) Remux-1080p.mkv", "Disc")]
    [InlineData("/films/Heat.1995.1080p.WEBRip.x264/heat.mkv", "WebRip")]
    [InlineData("/films/Heat (1995)/Heat (1995).mkv", "Unknown")]
    [InlineData("/films/Heat (1995)/Heat.1995.DVDRip.mkv", "Unknown")]
    [InlineData("/films/Charlotte's Web (2006)/Charlotte's Web (2006) 1080p.mkv", "Unknown")]
    [InlineData("/films/Charlotte's.Web.2006/Charlotte's.Web.2006.1080p.BluRay.mkv", "Disc")]
    [InlineData(null, "Unknown")]
    public void SourceComesFromTheName(string? path, string expected)
        => Assert.Equal(expected, UpgradeFinder.SourceOf(path).ToString());

    [Theory]
    [InlineData(1920, 1080, null)]
    [InlineData(1920, 800, null)] // widescreen 1080p
    [InlineData(1440, 1080, null)] // 4:3 1080p
    [InlineData(3840, 1600, null)]
    [InlineData(1280, 720, "720p")]
    [InlineData(1280, 534, "720p")]
    [InlineData(960, 720, "720p")]
    [InlineData(720, 576, "SD")]
    [InlineData(0, 0, null)] // not known
    public void LowResolutionIsNamed(int width, int height, string? expected)
        => Assert.Equal(expected, UpgradeFinder.LowResolution(width, height));

    [Fact]
    public void FirstSeenIsKeptPerReason()
    {
        var disc = new DiscRelease(Now, "US", true);
        var old = new FilmUpgrade { Key = "1", Resolution = "720p", LowFirstSeen = Now.AddDays(-30) };
        var film = new FilmUpgrade { Key = "1", Resolution = "720p", Disc = disc };

        CompletionistScanner.StampFirstSeen(film, old, Now);

        Assert.Equal((Now.AddDays(-30), Now), (film.LowFirstSeen!.Value, film.DiscFirstSeen!.Value));
    }

    [Fact]
    public void WeeklySummaryNamesOnlyNewDiscReleases()
    {
        FilmUpgrade Film(string name, DateTime? disc) => new() { Key = name, Name = name, Resolution = "720p", LowFirstSeen = Now.AddDays(-1), DiscFirstSeen = disc };
        var report = new ScanReport
        {
            DiscsFirstCheckedAt = Now.AddDays(-5),
            Upgrades = [Film("First look", Now.AddDays(-5)), Film("Fresh", Now.AddDays(-2)), Film("Only small", null)],
        };

        string Week() => Jellyfin.Plugin.Completionist.Notifications.DiscordMessageBuilder.BuildWeeklySummary(report, Now, string.Empty)["embeds"]![0]!["description"]!.GetValue<string>();

        Assert.EndsWith("💿 **New Blu-ray upgrades:** 1 film\n• **Fresh**", Week());
        report.DiscsFirstCheckedAt = null;
        Assert.DoesNotContain("upgrades", Week());
    }

    [Fact]
    public void ADiscCopyMeansNoUpgradeIsNeeded()
    {
        Assert.Equal(VideoSource.WebDl, UpgradeFinder.FindWebCopy(["/f/A (2000)/A WEB-DL.mkv", null, "/f/A (2000)/A.mkv"])?.Source);
        Assert.Null(UpgradeFinder.FindWebCopy(["/f/A (2000)/A WEB-DL.mkv", "/f/A (2000)/A Bluray-1080p.mkv"]));
        Assert.Null(UpgradeFinder.FindWebCopy(["/f/A (2000)/A.mkv"]));
    }

    private static string Release(string country, int type, string date, string note)
        => $$"""{"iso_3166_1":"{{country}}","release_dates":[{"type":{{type}},"release_date":"{{date}}T00:00:00.000Z","note":"{{note}}"}]}""";

    private static DiscRelease? Parse(params string[] countries)
        => UpgradeFinder.ParseDiscRelease("{\"id\":1,\"results\":[" + string.Join(',', countries) + "]}", Now);

    [Fact]
    public void ReleaseNotedAsBluRayWins()
    {
        var r = Parse(Release("US", 5, "2020-01-01", ""), Release("DE", 5, "2020-03-01", "Blu-ray"));

        Assert.Equal(new DiscRelease(new DateTime(2020, 3, 1, 0, 0, 0, DateTimeKind.Utc), "DE", true), r);
    }

    [Fact]
    public void UnspecifiedDiscStillCounts()
        => Assert.False(Parse(Release("US", 5, "2020-01-01", ""))!.SaysBluRay);

    [Theory]
    [InlineData(4, "2020-01-01", "")] // digital
    [InlineData(5, "2027-01-01", "Blu-ray")] // not out yet
    [InlineData(5, "2020-01-01", "DVD")]
    [InlineData(5, "1999-01-01", "")] // before Blu-ray existed
    public void OthersDoNot(int type, string date, string note)
        => Assert.Null(Parse(Release("US", type, date, note)));

    [Fact]
    public void NoReleasesAtAll()
    {
        Assert.Null(Parse());
        Assert.Null(UpgradeFinder.ParseDiscRelease("{}", Now));
    }

    [Fact]
    public void CachedDiscsSurviveARoundTripAndOldCachesLoad()
    {
        var disc = new DiscRelease(Now, "US", true);
        var file = new GuideClient.CacheFile { Discs = new() { [949] = new() { Fetched = Now, Release = disc } } };

        Assert.Equal(disc, JsonSerializer.Deserialize<GuideClient.CacheFile>(JsonSerializer.Serialize(file))!.Discs![949].Release);
        Assert.NotNull(JsonSerializer.Deserialize<GuideClient.CacheFile>("{}"));
    }
}
