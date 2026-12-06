using Microsoft.Extensions.Logging;
using MyTaskApp.Application.Abstractions;
using MyTaskApp.Application.Planning;
using MyTaskApp.Application.Reminders;
using MyTaskApp.Domain;
using MyTaskApp.Domain.Auditing;
using MyTaskApp.Domain.Lifecycle;
using MyTaskApp.Domain.Tasks;

namespace MyTaskApp.Application.Tasks;

public sealed record ReopenOccurrence(Guid OccurrenceId);

public sealed record ReopenConcludedChecklist(Guid TaskId);

public sealed class ReopenOccurrenceHandler(
    ITaskItemRepository tasks,
    IUnitOfWork unitOfWork,
    ITaskAuditLog audit,
    ICurrentUser currentUser,
    IUserClock clock,
    TimeProvider timeProvider,
    ILogger<ReopenOccurrenceHandler> logger)
{
    public async Task HandleAsync(
        ReopenOccurrence command,
        CancellationToken cancellationToken = default)
    {
        var task = await tasks.GetByOccurrenceIdAsync(command.OccurrenceId, cancellationToken);
        await ReopenAsync(task, command.OccurrenceId, cancellationToken);
    }

    public async Task HandleAsync(
        ReopenConcludedChecklist command,
        CancellationToken cancellationToken = default)
    {
        var task = await tasks.GetByIdAsync(command.TaskId, cancellationToken);

        if (task.Lifecycle is not TaskLifecycle.Completed)
        {
            throw new DomainException("Só é possível restaurar para pendente um checklist concluído.");
        }

        var occurrence = task.Occurrences
            .Where(occurrence => occurrence.Status is TaskItemStatus.Completed)
            .MaxBy(occurrence => occurrence.CompletedAt)
            ?? throw new DomainException("Este checklist não tem uma ocorrência concluída.");

        await ReopenAsync(task, occurrence.Id, cancellationToken);
    }

    private async Task ReopenAsync(
        TaskItem task,
        Guid occurrenceId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        var wasConcluded = task.ConcludedAt is not null;

        var occurrence = task.ReopenOccurrence(occurrenceId);

        // Voltou a ser pendente: o lembrete volta com ela, do zero.
        ReminderArming.Arm(task, occurrence, clock, now);

        await ChecklistConclusionAudit.RecordIfChangedAsync(
            audit, task, wasConcluded, now, currentUser.Name, cancellationToken);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        logger.LogInformation("TaskReopened {TaskId} {OccurrenceId}", task.Id, occurrenceId);
    }
}
