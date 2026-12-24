using OpsDashboard.Core.Messaging;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;
using OpsDashboard.Core.Signals;

namespace OpsDashboard.Plugins.Health;

/// <summary>Message queue counts for Signals, from every cloud's queues.</summary>
public sealed class MessagingSignals(MessagingService messaging) : ISignalSource
{
    public const string DeadLetter = "messaging.deadletter";
    public const string Active = "messaging.active";
    public const string Size = "messaging.size";

    public string Name => "Message queues";

    public IReadOnlyList<SignalMetric> Metrics { get; } =
    [
        new(DeadLetter, "Dead-lettered messages", "messages")
        {
            Description = "Per queue and topic subscription. Subjects are namespace/queue or namespace/topic/subscription.",
            Suggestions =
            [
                new("Dead letters arriving", SignalCondition.IncreasedBy)
                {
                    Description = "Any queue or subscription that got new dead letters in the last hour: messages failed processing too many times, or expired.",
                },
                new("Dead letters on one topic", SignalCondition.IncreasedBy)
                {
                    Description = "New dead letters on any subscription of one topic. Replace my-topic with yours.", Subject = "*/my-topic/*",
                },
                new("Dead letters piling up", SignalCondition.Above, 100)
                {
                    Description = "More than 100 waiting in a dead-letter queue: nobody is reprocessing them.", Severity = Severity.Error,
                },
                new("Dead letters surge", SignalCondition.IncreasedByPercent, 50)
                {
                    Description = "Dead letters up by half within 4 hours: something new is failing.", WindowHours = 4, Severity = Severity.Error,
                },
            ],
        },
        new(Active, "Messages waiting", "messages")
        {
            Description = "Active messages per queue and topic subscription: the backlog.",
            Suggestions =
            [
                new("Backlog growing fast", SignalCondition.IncreasedByPercent, 50)
                {
                    Description = "Waiting messages up by half within an hour: consumers are down or can't keep up.",
                },
                new("Large backlog", SignalCondition.Above, 1000) { Description = "More than 1,000 messages waiting." },
                new("Backlog stuck", SignalCondition.Unchanged)
                {
                    Description = "The count hasn't moved for 2 hours, so nothing is consuming. An empty queue also counts as unchanged: narrow this to queues that always have traffic.",
                    WindowHours = 2, Subject = "my-namespace/my-queue",
                },
            ],
        },
        new(Size, "Queue size", "MB")
        {
            Description = "Per queue, with its maximum size as the limit.",
            Suggestions =
            [
                new("Queue nearly full", SignalCondition.PercentOfLimitAbove, 80)
                {
                    Description = "Over 80% of its maximum size. When it's full, sends fail with a quota error.", Severity = Severity.Error,
                },
                new("Queue will be full within a day", SignalCondition.ReachesLimitWithin, 1)
                {
                    Description = "At the rate it grew over the last 6 hours, it hits its maximum size within a day.", WindowHours = 6, Severity = Severity.Error,
                },
            ],
        },
    ];

    public async Task<ProviderResult<IReadOnlyList<SignalSample>>> CollectAsync(IReadOnlyList<EnvironmentDefinition> environments, CancellationToken cancellationToken)
    {
        var covered = environments.Where(messaging.Covers).ToList();
        if (covered.Count == 0)
            return new ProviderResult<IReadOnlyList<SignalSample>>([], []);
        var result = await messaging.GetAsync(covered, cancellationToken);
        return new ProviderResult<IReadOnlyList<SignalSample>>(result.Items.SelectMany(Samples).ToList(), result.BlindSpots);
    }

    public static IEnumerable<SignalSample> Samples(MessageEntity entity)
    {
        const double MB = 1024 * 1024;
        yield return Sample(DeadLetter, entity.DeadLetter);
        yield return Sample(Active, entity.Active);
        if (entity.Kind == "Queue")
            yield return Sample(Size, Math.Round(entity.SizeBytes / MB, 2)) with { Limit = entity.MaxSizeBytes > 0 ? entity.MaxSizeBytes / MB : null };

        SignalSample Sample(string metric, double value) => new(metric, $"{entity.Namespace}/{entity.Name}", value)
        {
            EnvironmentName = entity.EnvironmentName,
            Provider = entity.Provider,
            ResourceId = entity.NamespaceId,
            Href = $"messaging?env={Uri.EscapeDataString(entity.EnvironmentName)}&q={Uri.EscapeDataString(entity.Name)}",
        };
    }
}
