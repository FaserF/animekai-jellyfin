using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

public enum SourceHealth
{
    Healthy,
    Down,
    Recovering
}

public sealed record SourceStatus(SourceHealth State, DateTime Since, DateTime? NextCheck, string? LastError);

/// <summary>
/// Circuit breaker for catalog and streaming sources with exponential backoff and optional background probing.
/// </summary>
public sealed class CatalogBreaker(int limit = 3, TimeSpan? window = null, TimeSpan? slow = null, bool probed = false)
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(15)
    ];

    private static readonly TimeSpan Spacing = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(30);
    private const int Needed = 3;

    private readonly object gate = new();
    private readonly TimeSpan window = window ?? TimeSpan.FromMinutes(2);
    private readonly TimeSpan slow = slow ?? TimeSpan.FromSeconds(8);
    private SourceHealth state;
    private DateTime since = DateTime.UtcNow;
    private DateTime downSince;
    private DateTime next;
    private DateTime first;
    private int failures;
    private int good;
    private int step = -1;
    private string? lastError;

    public string Name { get; init; } = "source";
    public ILogger? Logger { get; init; }
    public bool Probed => probed;

    public bool Usable(DateTime now)
    {
        lock (gate)
        {
            return state == SourceHealth.Healthy || (!probed && state == SourceHealth.Recovering);
        }
    }

    public bool Due(DateTime now)
    {
        lock (gate)
        {
            return state == SourceHealth.Healthy || (!probed && (state == SourceHealth.Recovering || now >= next));
        }
    }

    public bool Allow(DateTime now)
    {
        lock (gate)
        {
            if (state == SourceHealth.Healthy || (!probed && state == SourceHealth.Recovering))
            {
                return true;
            }

            if (probed || now < next)
            {
                return false;
            }

            next = now + Backoff[step];
            return true;
        }
    }

    public bool Success(DateTime now, TimeSpan took = default, TimeSpan? slow = null)
    {
        if (took > (slow ?? this.slow))
        {
            return Failure(now, $"answered after {took.TotalSeconds:0} s");
        }

        lock (gate)
        {
            if (probed && state != SourceHealth.Healthy)
            {
                return false;
            }
        }

        return Passed(now);
    }

    public bool Failure(DateTime now, string cause = "no answer")
    {
        lock (gate)
        {
            if (probed && state != SourceHealth.Healthy)
            {
                return false;
            }
        }

        return Failed(now, cause, false);
    }

    public bool Checked(DateTime now, string? problem) =>
        problem is null ? Passed(now) : Failed(now, problem, true);

    public SourceStatus Status(DateTime now)
    {
        lock (gate)
        {
            return new SourceStatus(
                state,
                state == SourceHealth.Healthy ? since : downSince,
                state == SourceHealth.Healthy ? null : next,
                lastError);
        }
    }

    private bool Passed(DateTime now)
    {
        SourceHealth? changed = null;
        lock (gate)
        {
            if (state == SourceHealth.Healthy)
            {
                failures = 0;
            }
            else if (state == SourceHealth.Down)
            {
                (state, good, next, changed) = (SourceHealth.Recovering, 1, now + Spacing, SourceHealth.Recovering);
            }
            else if (++good >= Needed)
            {
                (state, since, failures, changed) = (SourceHealth.Healthy, now, 0, SourceHealth.Healthy);
            }
            else
            {
                next = now + Spacing;
            }
        }

        if (changed == SourceHealth.Recovering)
        {
            Logger?.LogInformation("StreamHub {Name} answered a check; using it again after {More} more", Name, Needed - 1);
        }
        else if (changed == SourceHealth.Healthy)
        {
            Logger?.LogInformation("StreamHub {Name} answers again", Name);
        }

        return changed is not null;
    }

    private bool Failed(DateTime now, string cause, bool atOnce)
    {
        bool changed;
        TimeSpan wait;
        lock (gate)
        {
            lastError = cause;
            if (state == SourceHealth.Healthy)
            {
                if (now - first > window)
                {
                    (first, failures) = (now, 0);
                }

                if (++failures < limit && !atOnce)
                {
                    return false;
                }

                step = step >= 0 && now - since < Settled ? Math.Min(step + 1, Backoff.Length - 1) : 0;
                downSince = now;
            }
            else
            {
                step = Math.Min(step + 1, Backoff.Length - 1);
            }

            changed = state != SourceHealth.Down;
            state = SourceHealth.Down;
            wait = Backoff[step];
            next = now + wait;
        }

        if (changed)
        {
            Logger?.LogWarning("StreamHub {Name} is not responding ({Cause}); checking again in {Seconds} s", Name, cause, (int)wait.TotalSeconds);
        }

        return changed;
    }

    public static bool IsOutage(Exception ex, CancellationToken caller) => ex switch
    {
        SourceStatusException status => status.Status >= 500,
        HttpRequestException or IOException => true,
        OperationCanceledException => !caller.IsCancellationRequested,
        _ => false
    };

    public static string Cause(Exception ex) =>
        ex is SourceStatusException status ? "HTTP " + status.Status :
        ex is OperationCanceledException ? "no answer in time" :
        ex.GetType().Name;
}
