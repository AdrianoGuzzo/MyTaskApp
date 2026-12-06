using Microsoft.Extensions.Logging;
using MyTaskApp.Application.Abstractions;
using MyTaskApp.Domain.External;

namespace MyTaskApp.Application.External;

public sealed class AutomaticExternalRefresh(ExternalTaskSearch search, TimeProvider clock,
    ILogger<AutomaticExternalRefresh> logger)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1);
    private readonly Dictionary<string, (DateTimeOffset At, ExternalLink? Link)> _recent =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTimeOffset> _requests = new();
    private DateTimeOffset _pausedUntil;
    private int _generation;

    public async Task<ExternalLink?> ReadAsync(ExternalLink current, CancellationToken cancellationToken)
    {
        if (!current.Provider.Equals("Jira", StringComparison.OrdinalIgnoreCase)
            || clock.GetUtcNow() - current.SyncedAt < Interval)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var generation = search.ConnectionGeneration;
            if (_generation != generation)
            {
                _generation = generation;
                _recent.Clear();
                _pausedUntil = default;
            }

            var now = clock.GetUtcNow();
            foreach (var key in _recent.Where(entry => now - entry.Value.At >= Interval)
                         .Select(entry => entry.Key).ToArray())
            {
                _recent.Remove(key);
            }

            if (_recent.TryGetValue(current.Id, out var cached))
            {
                return cached.Link;
            }

            while (_requests.TryPeek(out var previous) && now - previous >= TimeSpan.FromMinutes(1))
            {
                _requests.Dequeue();
            }

            if (now < _pausedUntil || _requests.Count >= 10)
            {
                return null;
            }

            _requests.Enqueue(now);
            try
            {
                var issue = await search.GetAsync(current.Provider, current.Id, cancellationToken);
                if (generation != search.ConnectionGeneration)
                {
                    return null;
                }

                var readAt = clock.GetUtcNow();
                var link = issue?.ToLink(readAt);
                _recent[current.Id] = (readAt, link);
                return link;
            }
            catch (ExternalTaskUnavailableException exception)
            {
                logger.LogInformation("AutomaticExternalRefreshUnavailable {Failure}", exception.Failure);
                _pausedUntil = clock.GetUtcNow() + Interval;
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed class ApplyAutomaticExternalRefreshHandler(ITaskItemRepository tasks, IUnitOfWork unitOfWork)
{
    public async Task<bool> HandleAsync(Guid taskId, ExternalLink expected, ExternalLink fresh, CancellationToken token)
    {
        var changed = false;
        await unitOfWork.ExecuteInTransactionAsync(async ct =>
        {
            var task = await tasks.GetByIdAsync(taskId, ct);
            if (task.External is not { } current || !current.IsSameAs(expected)
                || current.SyncedAt != expected.SyncedAt || fresh.SyncedAt <= current.SyncedAt)
            {
                return;
            }

            task.RefreshExternal(fresh);
            await unitOfWork.SaveChangesAsync(ct);
            changed = true;
        }, token);
        return changed;
    }
}
