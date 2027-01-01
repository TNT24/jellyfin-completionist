using System.Net;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Completionist.Notifications;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Completionist.Tests;

public sealed class OutboxTests : IDisposable
{
    private const string Url = "https://discord.com/api/webhooks/1/abc";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "completionist-" + Guid.NewGuid().ToString("N"));
    private readonly FakeDiscord _server = new();

    private string File => Path.Combine(_dir, "sub", "outbox.json");

    // A new one each time, as after a server restart.
    private DiscordOutbox Outbox() => new(new DiscordNotifier(_server), File, NullLogger<DiscordOutbox>.Instance);

    private static OutboxMessage Msg(string text, bool keep = true) => DiscordOutbox.Wrap(new JsonObject { ["content"] = text }, keep);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public async Task FailedMessagesAreSentNextTimeInOrder()
    {
        _server.Answer = n => n == 2 ? throw new HttpRequestException("down") : HttpStatusCode.NoContent;
        var first = await Outbox().SendAsync(Url, [Msg("a"), Msg("b"), Msg("c")], default);
        Assert.Equal(2, first.Waiting);
        Assert.NotNull(first.Error);

        _server.Answer = _ => HttpStatusCode.NoContent;
        var second = await Outbox().SendAsync(Url, [Msg("d")], default);

        Assert.Equal(new OutboxResult(0, null), second);
        Assert.Equal(["a", "b", "c", "d"], _server.Accepted);
        Assert.False(System.IO.File.Exists(File));
    }

    [Fact]
    public async Task TimeoutsAreKeptToo()
    {
        _server.Answer = _ => throw new TaskCanceledException("timed out");
        Assert.Equal(1, (await Outbox().SendAsync(Url, [Msg("a")], default)).Waiting);
    }

    [Fact]
    public async Task CancellingKeepsTheMessages()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Outbox().SendAsync(Url, [Msg("a")], new CancellationToken(true)));
        await Outbox().SendAsync(Url, [], default);
        Assert.Equal(["a"], _server.Accepted);
    }

    [Fact]
    public async Task AMessageDiscordRejectsDoesntBlockTheRest()
    {
        _server.Answer = n => n == 1 ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent;
        var r = await Outbox().SendAsync(Url, [Msg("bad"), Msg("good")], default);

        Assert.Equal(0, r.Waiting);
        Assert.NotNull(r.Error);
        Assert.Equal(["good"], _server.Accepted);
    }

    [Fact]
    public async Task AllClearAndOldMessagesAreDropped()
    {
        _server.Answer = _ => HttpStatusCode.NotFound;
        var old = Msg("old");
        old.Created = DateTime.UtcNow.AddDays(-8);
        Assert.Equal(1, (await Outbox().SendAsync(Url, [old, Msg("all clear", keep: false)], default)).Waiting);

        _server.Answer = _ => HttpStatusCode.NoContent;
        await Outbox().SendAsync(Url, [], default);
        Assert.Empty(_server.Accepted);
    }

    [Fact]
    public async Task ClearForgetsWaitingMessages()
    {
        Outbox().Clear();
        _server.Answer = _ => HttpStatusCode.ServiceUnavailable;
        await Outbox().SendAsync(Url, [Msg("a")], default);
        Outbox().Clear();

        _server.Answer = _ => HttpStatusCode.NoContent;
        await Outbox().SendAsync(Url, [], default);
        Assert.Empty(_server.Accepted);
    }

    [Fact]
    public async Task MissingPosterSendsTheMessageWithoutIt()
    {
        var m = DiscordOutbox.Wrap(new JsonObject { ["content"] = "done", ["embeds"] = new JsonArray(new JsonObject { ["title"] = "x", ["image"] = new JsonObject { ["url"] = "attachment://poster.jpg" } }) });
        m.ImagePath = Path.Combine(_dir, "gone.jpg");
        m.ImageName = "poster.jpg";

        Assert.Null((await Outbox().SendAsync(Url, [m], default)).Error);
        Assert.DoesNotContain("attachment", _server.LastBody);
    }

    private sealed class FakeDiscord : HttpMessageHandler, IHttpClientFactory
    {
        private int _count;

        public Func<int, HttpStatusCode> Answer { get; set; } = _ => HttpStatusCode.NoContent;

        public List<string> Accepted { get; } = [];

        public string LastBody { get; private set; } = string.Empty;

        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            var status = Answer(++_count);
            if (status == HttpStatusCode.NoContent)
            {
                Accepted.Add(JsonNode.Parse(LastBody)!["content"]!.GetValue<string>());
            }

            return new HttpResponseMessage(status) { Content = new StringContent(string.Empty) };
        }
    }
}
