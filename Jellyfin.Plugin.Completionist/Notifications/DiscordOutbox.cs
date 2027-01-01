using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Completionist.Notifications;

/// <summary>A Discord message waiting to be sent.</summary>
public sealed class OutboxMessage
{
    /// <summary>Gets or sets when it was written (UTC).</summary>
    public DateTime Created { get; set; }

    /// <summary>Gets or sets the webhook payload.</summary>
    public string Payload { get; set; } = string.Empty;

    /// <summary>Gets or sets an image file to upload with it, or null.</summary>
    public string? ImagePath { get; set; }

    /// <summary>Gets or sets the name the image is uploaded under.</summary>
    public string? ImageName { get; set; }

    /// <summary>Gets or sets a value indicating whether it's worth sending later if it can't be sent now.</summary>
    public bool Keep { get; set; } = true;
}

/// <summary>How a round of sending went.</summary>
/// <param name="Waiting">Messages kept for the next try.</param>
/// <param name="Error">What went wrong, or null.</param>
public sealed record OutboxResult(int Waiting, Exception? Error);

/// <summary>
/// Sends messages to Discord and keeps what couldn't be sent, on disk, so the next check tries again. Without it a
/// change would be lost, as the next check no longer sees it as new.
/// </summary>
public sealed class DiscordOutbox
{
    private const int MaxWaiting = 50;
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private readonly DiscordNotifier _discord;
    private readonly ILogger<DiscordOutbox> _logger;
    private readonly string _path;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="DiscordOutbox"/> class.
    /// </summary>
    /// <param name="discord">Discord notifier.</param>
    /// <param name="paths">Application paths.</param>
    /// <param name="logger">Logger.</param>
    public DiscordOutbox(DiscordNotifier discord, IApplicationPaths paths, ILogger<DiscordOutbox> logger)
        : this(discord, Path.Combine(paths.PluginConfigurationsPath, "Completionist", "outbox.json"), logger)
    {
    }

    internal DiscordOutbox(DiscordNotifier discord, string path, ILogger<DiscordOutbox> logger)
    {
        _discord = discord;
        _path = path;
        _logger = logger;
    }

    /// <summary>Wraps a payload for sending.</summary>
    /// <param name="payload">The webhook payload.</param>
    /// <param name="keep">Whether to keep it if it can't be sent now.</param>
    /// <returns>The message.</returns>
    public static OutboxMessage Wrap(JsonObject payload, bool keep = true)
        => new() { Created = DateTime.UtcNow, Payload = payload.ToJsonString(), Keep = keep };

    /// <summary>Sends what's waiting from earlier, then the new messages, in order. Stops at the first failure and keeps the rest.</summary>
    /// <param name="webhookUrl">The webhook URL.</param>
    /// <param name="messages">New messages; may be empty to only retry.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How it went. Only throws when cancelled, after saving what's left.</returns>
    public async Task<OutboxResult> SendAsync(string webhookUrl, IEnumerable<OutboxMessage> messages, CancellationToken cancellationToken)
    {
        // Not cancellable: the new messages have to end up in the file even when the server is shutting down.
        await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var waiting = Load();
            var hadWaiting = waiting.Count > 0;
            var queue = waiting.Where(m => DateTime.UtcNow - m.Created < MaxAge).Concat(messages).ToList();
            Exception? error = null;
            try
            {
                while (queue.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await SendOneAsync(webhookUrl, queue[0], cancellationToken).ConfigureAwait(false);
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
                    {
                        // Discord will never take this one; don't let it block the others.
                        error = ex;
                    }

                    queue.RemoveAt(0);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Includes timeouts, which HttpClient reports as a cancellation.
                error = ex;
            }
            finally
            {
                queue = queue.Where(m => m.Keep).TakeLast(MaxWaiting).ToList();
                if (hadWaiting || queue.Count > 0)
                {
                    Save(queue);
                }
            }

            return new OutboxResult(queue.Count, error);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Drops everything that's waiting.</summary>
    public void Clear()
    {
        _lock.Wait();
        try
        {
            Save([]);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task SendOneAsync(string webhookUrl, OutboxMessage message, CancellationToken cancellationToken)
    {
        var payload = JsonNode.Parse(message.Payload)!.AsObject();
        if (message.ImagePath is not null && message.ImageName is not null)
        {
            byte[]? image = null;
            try
            {
                image = await File.ReadAllBytesAsync(message.ImagePath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The poster is gone or unreadable: send the message without it.
                (payload["embeds"]?[0] as JsonObject)?.Remove("image");
            }

            if (image is not null)
            {
                await _discord.SendWithImageAsync(webhookUrl, payload, image, message.ImageName, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await _discord.SendAsync(webhookUrl, [payload], cancellationToken).ConfigureAwait(false);
    }

    private List<OutboxMessage> Load()
    {
        try
        {
            return File.Exists(_path) ? JsonSerializer.Deserialize<List<OutboxMessage>>(File.ReadAllText(_path)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Ignoring unreadable waiting Discord messages at {Path}", _path);
            return [];
        }
    }

    private void Save(List<OutboxMessage> messages)
    {
        try
        {
            if (messages.Count == 0)
            {
                File.Delete(_path);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(messages));
            File.Move(tmp, _path, true);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing was ever saved, so there's nothing to delete.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Couldn't save waiting Discord messages to {Path}", _path);
        }
    }
}
