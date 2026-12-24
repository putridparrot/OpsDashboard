using OpsDashboard.Core.Explanations;
using OpsDashboard.Core.Model;
using OpsDashboard.Core.Providers;

namespace OpsDashboard.Core.Messaging;

/// <summary>A queue, or a topic subscription, with its message counts and the settings that explain them. No messages are read.</summary>
public sealed record MessageEntity
{
    public required string Provider { get; init; }

    /// <summary>The namespace (or broker) it belongs to.</summary>
    public required string Namespace { get; init; }
    public required string NamespaceId { get; init; }
    public string EnvironmentName { get; init; } = "";

    /// <summary>"Queue" or "Subscription".</summary>
    public required string Kind { get; init; }

    /// <summary>The queue name, or "topic/subscription".</summary>
    public required string Name { get; init; }
    public long Active { get; init; }
    public long DeadLetter { get; init; }
    public long Scheduled { get; init; }
    public long TransferDeadLetter { get; init; }
    public long SizeBytes { get; init; }
    public long MaxSizeBytes { get; init; }
    public DateTimeOffset? LastAccessed { get; init; }
    public string Status { get; init; } = "Active";

    public int? MaxDeliveryCount { get; init; }
    public TimeSpan? LockDuration { get; init; }
    public TimeSpan? DefaultTimeToLive { get; init; }
    public bool DeadLetterOnExpiration { get; init; }
    public bool DeadLetterOnFilterException { get; init; }
    public bool RequiresSession { get; init; }
    public string? ForwardTo { get; init; }
    public string? ForwardDeadLetteredTo { get; init; }

    /// <summary>The provider's portal page for it.</summary>
    public string? Url { get; init; }

    /// <summary>A read-only command that shows its counts.</summary>
    public string? Command { get; init; }

    public string Key => $"{NamespaceId}|{Name}".ToLowerInvariant();

    public double? PercentFull => Kind == "Queue" && MaxSizeBytes > 0 ? 100.0 * SizeBytes / MaxSizeBytes : null;
}

/// <summary>Counts at one check, kept to spot trends.</summary>
public sealed record MessageSample(DateTimeOffset At, long Active, long DeadLetter);

public sealed record MessagingProblem(Severity Severity, string Kind, string Title)
{
    public string? Detail { get; init; }
}

public sealed class MessagingThresholds
{
    /// <summary>Dead letters above this are flagged (0: any dead letter).</summary>
    public long DeadLetterThreshold { get; set; }

    /// <summary>Active messages above this, still growing, are flagged.</summary>
    public long BacklogThreshold { get; set; } = 1000;

    /// <summary>How many checks in a row the backlog must grow before it's flagged.</summary>
    public int GrowingChecks { get; set; } = 3;
}

/// <summary>Judges a queue or subscription from its counts now and at previous checks. Pure, so it is unit tested.</summary>
public static class MessagingRules
{
    public static IReadOnlyList<MessagingProblem> Evaluate(MessageEntity entity, IReadOnlyList<MessageSample> history, MessagingThresholds thresholds)
    {
        var problems = new List<MessagingProblem>();
        var previous = history.Count > 0 ? history[^1] : null;

        if (entity.DeadLetter > thresholds.DeadLetterThreshold)
        {
            var added = previous is null ? 0 : entity.DeadLetter - previous.DeadLetter;
            problems.Add(new MessagingProblem(entity.DeadLetter >= 100 || added >= 50 ? Severity.Error : Severity.Warning, "dead-letter",
                $"{entity.Name}: {entity.DeadLetter:N0} dead-lettered message{(entity.DeadLetter == 1 ? "" : "s")}")
            {
                Detail = added > 0
                    ? $"{added:N0} new since the last check. Messages land here after failing processing too many times or expiring."
                    : "Messages land here after failing processing too many times or expiring; nothing reprocesses them on its own.",
            });
        }

        // Growing for several checks in a row: consumers are down or can't keep up.
        var counts = history.TakeLast(Math.Max(thresholds.GrowingChecks - 1, 0)).Select(s => s.Active).Append(entity.Active).ToList();
        var growing = counts.Count >= thresholds.GrowingChecks && counts.Zip(counts.Skip(1)).All(p => p.Second > p.First);
        if (entity.Active >= thresholds.BacklogThreshold && growing)
        {
            problems.Add(new MessagingProblem(entity.Active >= thresholds.BacklogThreshold * 10 ? Severity.Error : Severity.Warning, "backlog",
                $"{entity.Name}: backlog growing ({string.Join(" → ", counts.Select(c => c.ToString("N0")))})")
            {
                Detail = "Messages are arriving faster than they're processed: is the consumer running, scaled out and healthy?",
            });
        }
        else if (entity.Active >= thresholds.BacklogThreshold * 10)
        {
            problems.Add(new MessagingProblem(Severity.Warning, "backlog", $"{entity.Name}: {entity.Active:N0} messages waiting"));
        }

        if (entity.PercentFull is >= 80 and var full)
        {
            problems.Add(new MessagingProblem(Severity.Error, "size", $"{entity.Name}: {full:0}% full")
            {
                Detail = "When it's full, sends fail with a quota error.",
            });
        }

        if (!entity.Status.Equals("Active", StringComparison.OrdinalIgnoreCase))
            problems.Add(new MessagingProblem(Severity.Warning, "status", $"{entity.Name} is {entity.Status}"));
        return problems;
    }

    public static FindingReport Finding(MessageEntity entity, MessagingProblem problem) =>
        new($"messaging|{entity.Key}|{problem.Kind}", problem.Severity, $"{entity.Namespace}: {problem.Title}", problem.Detail ?? "")
        {
            Provider = entity.Provider,
            ResourceId = entity.NamespaceId,
            EnvironmentName = entity.EnvironmentName,
            Evidence =
            [
                new EvidenceLink("Message queues", $"messaging?env={Uri.EscapeDataString(entity.EnvironmentName)}&q={Uri.EscapeDataString(entity.Name)}"),
                .. entity.Url is null ? Array.Empty<EvidenceLink>() : [new EvidenceLink("Open in the portal", entity.Url)],
                .. entity.Command is null ? Array.Empty<EvidenceLink>() : [new EvidenceLink("See it yourself", Command: entity.Command)],
            ],
        };

    /// <summary>
    /// The likely causes of a problem (dead letters, a backlog, a status other than Active, nearly full), from the entity's
    /// counts, settings and history. Never from messages: this app doesn't peek or read them.
    /// </summary>
    public static IReadOnlyList<KnownError> Causes(MessageEntity entity, MessagingProblem problem, IReadOnlyList<MessageSample> history, DateTimeOffset now)
    {
        var causes = new List<KnownError>();
        var previous = history.Count > 0 ? history[^1] : null;
        var idle = entity.LastAccessed is { } used ? now - used : (TimeSpan?)null;
        var noConsumer = entity.Active > 0 && idle > TimeSpan.FromHours(1);
        var deadLettersRising = previous is not null && entity.DeadLetter > previous.DeadLetter;

        switch (problem.Kind)
        {
            case "dead-letter":
                var max = entity.MaxDeliveryCount is { } n ? $"{n}" : "its max delivery count";
                causes.Add(new("Max delivery count", $"The usual cause: a consumer received each message {max} time{(entity.MaxDeliveryCount == 1 ? "" : "s")} without completing it, because it threw, abandoned it, or its lock ran out. The consumer's own logs and exceptions at those times say why it failed."
                    + (entity.MaxDeliveryCount is <= 3 ? $" With only {max}, even a short outage of something it depends on exhausts the retries." : "")));
                if (entity.LockDuration is { } lockFor)
                    causes.Add(new("Lock lost", $"The lock lasts {Span(lockFor)}. A consumer that takes longer without renewing it loses the message (MessageLockLostException), it's redelivered, and each attempt counts towards the max delivery count. Slow processing, or a stalled dependency, dead-letters messages this way."));
                if (entity.RequiresSession)
                    causes.Add(new("Sessions", "This entity needs sessions: a consumer that loses its session lock (SessionLockLostException) has its in-flight messages redelivered, and those deliveries count too."));
                causes.Add(entity.DeadLetterOnExpiration
                    ? new("Expired (TTL)", $"Messages that wait longer than their time to live{(entity.DefaultTimeToLive is { } ttl && ttl < TimeSpan.FromDays(3650) ? $" ({Span(ttl)} by default here)" : "")} are dead-lettered here. If the consumer was down or behind, they may have expired rather than failed.")
                    : new("Not expiry", "Dead-lettering on expiry is off, so expired messages are dropped, not moved here: these dead letters were failed or rejected, not expired."));
                if (entity.DeadLetterOnFilterException)
                    causes.Add(new("Filter errors", "This subscription dead-letters messages its filter rules can't evaluate (e.g. a property of the wrong type)."));
                causes.Add(new("Dead-lettered by code", "The consumer can also dead-letter a message on purpose (e.g. invalid content). Each dead letter carries a DeadLetterReason and description; look at them in the portal's Service Bus Explorer (this app never reads messages)."));
                if (deadLettersRising)
                    causes.Add(new("Happening now", $"{entity.DeadLetter - previous!.DeadLetter:N0} more since the last check, so the fault is current rather than an old leftover."));
                break;

            case "backlog":
                if (entity.Status.Equals("ReceiveDisabled", StringComparison.OrdinalIgnoreCase) || entity.Status.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                    causes.Add(new($"Status {entity.Status}", "Receiving is switched off on this entity, so nothing can take messages off it however healthy the consumer is."));
                if (noConsumer)
                    causes.Add(new("No consumer", $"Nothing has used it for {Ago(idle!.Value)} though messages are waiting: the consumer is likely down, scaled to zero, crashing on start, or pointed at another namespace or name."));
                else if (deadLettersRising)
                    causes.Add(new("Consumer failing", "Dead letters are rising alongside the backlog: the consumer is running but failing on messages, so they're retried and pile up."));
                else
                    causes.Add(new("Consumer too slow", "The consumer is connected but not keeping up: too few instances, low concurrency (e.g. MaxConcurrentCalls), or something it calls per message (a database or API) is slow. A burst from senders does the same for a while."));
                if (entity.RequiresSession)
                    causes.Add(new("Sessions", "With sessions, throughput is limited by how many sessions are processed at once (MaxConcurrentSessions); one busy session is processed in order by one consumer."));
                if (entity.DeadLetterOnExpiration && entity.DefaultTimeToLive is { } ttl2 && ttl2 < TimeSpan.FromDays(3650))
                    causes.Add(new("Will expire", $"Messages waiting longer than {Span(ttl2)} will be dead-lettered as expired."));
                break;

            case "status":
                causes.Add(entity.Status switch
                {
                    "Disabled" => new("Disabled", "Sends and receives are both refused (senders and receivers get MessagingEntityDisabledException). Someone, or automation, disabled it; set it back to Active when it should run."),
                    "SendDisabled" => new("SendDisabled", "Senders are refused, but consumers can still drain what's there. Often set during a migration or to stop a flood."),
                    "ReceiveDisabled" => new("ReceiveDisabled", "Sends still work but nothing can receive, so messages pile up until it's set back to Active."),
                    _ => new(entity.Status, "The entity isn't in its normal Active state: it may be being created, deleted or restored."),
                });
                break;

            case "size":
                causes.Add(new("Nearly full", "Sends fail with QuotaExceededException once it's full. Waiting and dead-lettered messages both count towards the size, so a stalled consumer or an uncleared dead-letter queue fills it."));
                if (entity.DeadLetter > 0)
                    causes.Add(new("Dead letters count", $"{entity.DeadLetter:N0} dead-lettered messages are part of that size; clearing them frees room."));
                break;
        }

        if (entity.TransferDeadLetter > 0)
            causes.Add(new("Couldn't forward", $"{entity.TransferDeadLetter:N0} message{(entity.TransferDeadLetter == 1 ? "" : "s")} couldn't be auto-forwarded{(entity.ForwardTo is { } to ? $" to {to}" : "")}: the destination is missing, disabled or full, or the forwarding chain is too long."));
        if (entity.ForwardDeadLetteredTo is { } dlqTo)
            causes.Add(new("Dead letters forwarded", $"Dead letters are forwarded to {dlqTo}, so look there too."));
        return causes;
    }

    public static string Span(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{t.TotalDays:0.#} day{(t.TotalDays == 1 ? "" : "s")}" : t.TotalHours >= 1 ? $"{t.TotalHours:0.#} h" : t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0.#} min" : $"{t.TotalSeconds:0} s";

    public static string Ago(TimeSpan span) =>
        span.TotalDays >= 2 ? $"{span.TotalDays:0} days" : span.TotalHours >= 1 ? $"{span.TotalHours:0.#} h" : $"{Math.Max(span.TotalMinutes, 1):0} min";
}

/// <summary>Implemented by cloud plugins that read message queues (Azure Service Bus; later SQS, Pub/Sub). Counts and settings only.</summary>
public interface IMessagingProvider
{
    string Provider { get; }

    string SourceName { get; }

    Task<ProviderResult<IReadOnlyList<MessageEntity>>> ListAsync(IReadOnlyList<CloudScope> scopes, CancellationToken cancellationToken);
}
