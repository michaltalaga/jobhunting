using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace JobHunting.Server;

public sealed record ServerEvent(string Type, string Data);

/// <summary>Fans job changes out to every connected SPA (server-sent events).</summary>
public sealed class JobEvents
{
    private readonly Lock _gate = new();
    private readonly List<Channel<ServerEvent>> _subscribers = [];

    public void PublishJob(JobSummary job) =>
        Publish(new ServerEvent("job", JsonSerializer.Serialize(job, Json.Compact)));

    public void PublishDeleted(string id) =>
        Publish(new ServerEvent("deleted", JsonSerializer.Serialize(new { id }, Json.Compact)));

    public void PublishQueue(QueueState state) =>
        Publish(new ServerEvent("queue", JsonSerializer.Serialize(state, Json.Compact)));

    private void Publish(ServerEvent e)
    {
        lock (_gate)
            foreach (var subscriber in _subscribers) subscriber.Writer.TryWrite(e);
    }

    public async IAsyncEnumerable<ServerEvent> Subscribe([EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<ServerEvent>();
        lock (_gate) _subscribers.Add(channel);
        try
        {
            await foreach (var e in channel.Reader.ReadAllAsync(ct)) yield return e;
        }
        finally
        {
            lock (_gate) _subscribers.Remove(channel);
        }
    }
}
