using Beacon.Notifications.Models;

namespace Beacon.Notifications.Persistence;

public interface INotificationRepository
{
    Task EnsureIndexesAsync(CancellationToken cancellationToken);
    Task<bool> HasTeamsAsync(CancellationToken cancellationToken);
    Task SeedDemoDataAsync(DateTime now, CancellationToken cancellationToken);
    Task<IReadOnlyList<UserProfile>> GetUsersAsync(CancellationToken cancellationToken);
    Task<UserProfile?> GetUserAsync(string userId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Team>> GetTeamsAsync(CancellationToken cancellationToken);
    Task<Team?> GetTeamAsync(string teamId, CancellationToken cancellationToken);
    Task<IReadOnlyList<EscalationPolicy>> GetPoliciesAsync(string teamId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Schedule>> GetSchedulesAsync(string teamId, CancellationToken cancellationToken);
    Task CreateScheduleAsync(Schedule schedule, CancellationToken cancellationToken);
    Task<(EscalationState State, bool Created)> CreateEscalationIfAbsentAsync(
        EscalationState state,
        CancellationToken cancellationToken);
    Task<EscalationState?> GetEscalationAsync(string incidentId, CancellationToken cancellationToken);
    Task<IReadOnlyList<EscalationState>> GetDueEscalationsAsync(DateTime now, CancellationToken cancellationToken);
    Task<EscalationState?> TryAdvanceEscalationAsync(
        string incidentId,
        int expectedLevel,
        DateTime dueAt,
        int nextLevel,
        DateTime? nextEscalationAt,
        EscalationStatus status,
        CancellationToken cancellationToken);
    Task<EscalationState?> ForceAdvanceEscalationAsync(
        string incidentId,
        int expectedLevel,
        int nextLevel,
        DateTime? nextEscalationAt,
        EscalationStatus status,
        CancellationToken cancellationToken);
    Task<bool> StopEscalationAsync(string incidentId, CancellationToken cancellationToken);
    Task<bool> CheckHealthAsync(CancellationToken cancellationToken);
}
