using Beacon.Common.V1;
using Beacon.Events.V1;
using Beacon.Notifications.Channels;
using Beacon.Notifications.Messaging;
using Beacon.Notifications.Models;
using Beacon.Notifications.Persistence;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;

namespace Beacon.Notifications.Services;

public sealed class EscalationService(
    INotificationRepository repository,
    OnCallService onCallService,
    INotificationChannel channel,
    INotificationEventPublisher eventPublisher,
    ILogger<EscalationService> logger)
{
    public async Task HandleIncidentOpenedAsync(IncidentOpened incident, CancellationToken cancellationToken)
    {
        var team = await onCallService.ResolveTeamForServiceAsync(incident.Service, cancellationToken);
        if (team is null)
        {
            logger.LogWarning(
                "No notification team is configured for service {Service} in incident {IncidentId}",
                incident.Service,
                incident.IncidentId);
            return;
        }

        var policy = (await repository.GetPoliciesAsync(team.Id, cancellationToken)).FirstOrDefault();
        if (policy is null || policy.Levels.Count == 0)
        {
            logger.LogWarning(
                "No escalation policy is configured for team {TeamId}",
                team.Id);
            return;
        }

        var levels = policy.Levels.OrderBy(level => level.Level).ToArray();
        var firstLevel = levels.FirstOrDefault(level => level.Level == 1);
        if (firstLevel is null)
        {
            logger.LogWarning("Escalation policy {PolicyId} has no level 1", policy.Id);
            return;
        }
        var now = DateTime.UtcNow;
        var recipients = await onCallService.GetLevelRecipientsAsync(
            team,
            policy,
            firstLevel.Level,
            now,
            cancellationToken);
        var initialState = new EscalationState
        {
            IncidentId = incident.IncidentId,
            TeamId = team.Id,
            Service = incident.Service,
            Title = incident.Title,
            Severity = incident.Severity,
            PolicyId = policy.Id,
            CurrentLevel = firstLevel.Level,
            NextEscalationAt = recipients.Count == 0
                ? now
                : now.AddMinutes(Math.Max(0, firstLevel.WaitMinutes)),
            Status = EscalationStatus.Active
        };
        var (_, created) = await repository.CreateEscalationIfAbsentAsync(initialState, cancellationToken);
        if (!created)
        {
            logger.LogDebug("Ignoring duplicate incident.opened for {IncidentId}", incident.IncidentId);
            return;
        }

        if (recipients.Count > 0)
        {
            await NotifyPeopleAsync(initialState, firstLevel.Level, recipients, cancellationToken);
            return;
        }

        logger.LogWarning(
            "No one is on call for team {TeamId}; immediately advancing incident {IncidentId}",
            team.Id,
            incident.IncidentId);
        await ProcessDueEscalationAsync(incident.IncidentId, now, cancellationToken);
    }

    public async Task HandleIncidentAcknowledgedAsync(
        IncidentAcknowledged incident,
        CancellationToken cancellationToken)
    {
        await StopAndNotifyAsync(incident.IncidentId, "acknowledged", cancellationToken);
    }

    public async Task HandleIncidentResolvedAsync(
        IncidentResolved incident,
        CancellationToken cancellationToken)
    {
        await StopAndNotifyAsync(incident.IncidentId, "resolved", cancellationToken);
    }

    public async Task ProcessDueEscalationAsync(
        string incidentId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var state = await repository.GetEscalationAsync(incidentId, cancellationToken);
            if (state is null ||
                state.Status != EscalationStatus.Active ||
                state.NextEscalationAt is null ||
                state.NextEscalationAt > now)
            {
                return;
            }

            var policies = await repository.GetPoliciesAsync(state.TeamId, cancellationToken);
            var policy = policies.FirstOrDefault(item => item.Id == state.PolicyId);
            if (policy is null)
            {
                logger.LogError(
                    "Escalation policy {PolicyId} for incident {IncidentId} no longer exists",
                    state.PolicyId,
                    state.IncidentId);
                await repository.TryAdvanceEscalationAsync(
                    state.IncidentId,
                    state.CurrentLevel,
                    now,
                    state.CurrentLevel,
                    null,
                    EscalationStatus.Exhausted,
                    cancellationToken);
                return;
            }

            var levels = policy.Levels.OrderBy(level => level.Level).ToArray();
            var current = levels.FirstOrDefault(level => level.Level == state.CurrentLevel);
            if (current is null)
            {
                logger.LogError(
                    "Escalation policy {PolicyId} does not contain level {Level}",
                    policy.Id,
                    state.CurrentLevel);
                await repository.TryAdvanceEscalationAsync(
                    state.IncidentId,
                    state.CurrentLevel,
                    now,
                    state.CurrentLevel,
                    null,
                    EscalationStatus.Exhausted,
                    cancellationToken);
                return;
            }

            var next = levels.FirstOrDefault(level => level.Level > current.Level);
            if (next is null)
            {
                await repository.TryAdvanceEscalationAsync(
                    state.IncidentId,
                    state.CurrentLevel,
                    now,
                    state.CurrentLevel,
                    null,
                    EscalationStatus.Exhausted,
                    cancellationToken);
                logger.LogInformation("Escalation exhausted for incident {IncidentId}", incidentId);
                return;
            }

            var team = await repository.GetTeamAsync(state.TeamId, cancellationToken);
            if (team is null)
            {
                logger.LogError(
                    "Team {TeamId} for incident {IncidentId} no longer exists",
                    state.TeamId,
                    state.IncidentId);
                await repository.TryAdvanceEscalationAsync(
                    state.IncidentId,
                    state.CurrentLevel,
                    now,
                    next.Level,
                    null,
                    EscalationStatus.Exhausted,
                    cancellationToken);
                return;
            }

            var recipients = await onCallService.GetLevelRecipientsAsync(
                team,
                policy,
                next.Level,
                now,
                cancellationToken);
            var nextStatus = recipients.Count == 0 && !levels.Any(level => level.Level > next.Level)
                ? EscalationStatus.Exhausted
                : EscalationStatus.Active;
            DateTime? nextAt = recipients.Count == 0 || nextStatus == EscalationStatus.Exhausted
                ? nextStatus == EscalationStatus.Active ? now : null
                : now.AddMinutes(Math.Max(0, next.WaitMinutes));
            var updated = await repository.TryAdvanceEscalationAsync(
                state.IncidentId,
                state.CurrentLevel,
                now,
                next.Level,
                nextAt,
                nextStatus,
                cancellationToken);
            if (updated is null)
            {
                return;
            }

            await eventPublisher.PublishEscalationTriggeredAsync(
                incidentId,
                state.CurrentLevel,
                next.Level,
                recipients,
                cancellationToken);
            if (recipients.Count > 0)
            {
                await NotifyPeopleAsync(updated, next.Level, recipients, cancellationToken);
            }
            else
            {
                logger.LogWarning(
                    "No one is on call at escalation level {Level} for incident {IncidentId}",
                    next.Level,
                    incidentId);
            }

            if (updated.Status != EscalationStatus.Active || recipients.Count > 0)
            {
                return;
            }
        }
    }

    public async Task<EscalationResult> ForceEscalateAsync(
        string incidentId,
        CancellationToken cancellationToken)
    {
        var state = await repository.GetEscalationAsync(incidentId, cancellationToken)
            ?? throw new KeyNotFoundException($"No escalation is tracked for incident '{incidentId}'.");

        if (state.Status == EscalationStatus.Exhausted)
        {
            throw new ArgumentException("Escalation is already exhausted.");
        }

        var policies = await repository.GetPoliciesAsync(state.TeamId, cancellationToken);
        var policy = policies.FirstOrDefault(item => item.Id == state.PolicyId)
            ?? throw new InvalidOperationException(
                $"Escalation policy '{state.PolicyId}' for incident '{incidentId}' no longer exists.");
        var levels = policy.Levels.OrderBy(level => level.Level).ToArray();
        var current = levels.FirstOrDefault(level => level.Level == state.CurrentLevel)
            ?? throw new ArgumentException(
                $"Escalation policy '{policy.Id}' does not contain level {state.CurrentLevel}.");
        var next = levels.FirstOrDefault(level => level.Level > current.Level)
            ?? throw new ArgumentException("Escalation is already at its final level.");

        var team = await repository.GetTeamAsync(state.TeamId, cancellationToken)
            ?? throw new KeyNotFoundException($"Team '{state.TeamId}' was not found.");

        var previousLevel = state.CurrentLevel;
        var now = DateTime.UtcNow;
        var recipients = await onCallService.GetLevelRecipientsAsync(
            team,
            policy,
            next.Level,
            now,
            cancellationToken);
        var nextStatus = recipients.Count == 0 && !levels.Any(level => level.Level > next.Level)
            ? EscalationStatus.Exhausted
            : EscalationStatus.Active;
        DateTime? nextAt = recipients.Count == 0 || nextStatus == EscalationStatus.Exhausted
            ? nextStatus == EscalationStatus.Active ? now : null
            : now.AddMinutes(Math.Max(0, next.WaitMinutes));

        var updated = await repository.ForceAdvanceEscalationAsync(
            state.IncidentId,
            previousLevel,
            next.Level,
            nextAt,
            nextStatus,
            cancellationToken)
            ?? throw new InvalidOperationException(
                "The escalation state changed concurrently; try again.");

        await eventPublisher.PublishEscalationTriggeredAsync(
            incidentId,
            previousLevel,
            next.Level,
            recipients,
            cancellationToken);
        if (recipients.Count > 0)
        {
            await NotifyPeopleAsync(updated, next.Level, recipients, cancellationToken);
        }
        else
        {
            logger.LogWarning(
                "No one is on call at escalation level {Level} for incident {IncidentId}",
                next.Level,
                incidentId);
        }

        logger.LogInformation(
            "Manually escalated incident {IncidentId} from level {FromLevel} to level {ToLevel}",
            incidentId,
            previousLevel,
            next.Level);

        return new EscalationResult(previousLevel, next.Level, updated.Status);
    }

    private async Task NotifyPeopleAsync(
        EscalationState state,
        int level,
        IReadOnlyCollection<OnCallPerson> recipients,
        CancellationToken cancellationToken)
    {
        var message = NotificationMessageFormatter.FormatIncident(
            state.IncidentId,
            state.Title,
            state.Service,
            state.Severity,
            level,
            recipients);
        var success = await channel.SendAsync(message, cancellationToken);
        foreach (var recipient in recipients)
        {
            await eventPublisher.PublishNotificationSentAsync(
                state.IncidentId,
                recipient,
                channel.Name,
                success,
                cancellationToken);
        }
    }

    private async Task StopAndNotifyAsync(
        string incidentId,
        string status,
        CancellationToken cancellationToken)
    {
        var state = await repository.GetEscalationAsync(incidentId, cancellationToken);
        if (state is not null &&
            state.Status != EscalationStatus.Active)
        {
            return;
        }

        if (state is not null &&
            !await repository.StopEscalationAsync(incidentId, cancellationToken))
        {
            return;
        }

        await channel.SendAsync(
            NotificationMessageFormatter.FormatStatus(incidentId, status),
            cancellationToken);
    }
}
