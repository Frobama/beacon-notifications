using Beacon.Notifications.Models;
using Beacon.Notifications.Persistence;

namespace Beacon.Notifications.Tests;

internal sealed class InMemoryNotificationRepository : INotificationRepository
{
    private readonly object _gate = new();
    private readonly Dictionary<string, UserProfile> _users = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Team> _teams = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Schedule> _schedules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EscalationPolicy> _policies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EscalationState> _escalations = new(StringComparer.Ordinal);

    public bool IsHealthy { get; set; } = true;

    public Exception? HealthException { get; set; }

    public void Add(UserProfile user)
    {
        lock (_gate)
        {
            _users[user.Id] = user;
        }
    }

    public void Add(Team team)
    {
        lock (_gate)
        {
            _teams[team.Id] = team;
        }
    }

    public void Add(Schedule schedule)
    {
        lock (_gate)
        {
            _schedules[schedule.Id] = schedule;
        }
    }

    public void Add(EscalationPolicy policy)
    {
        lock (_gate)
        {
            _policies[policy.Id] = policy;
        }
    }

    public void Remove(EscalationPolicy policy)
    {
        lock (_gate)
        {
            _policies.Remove(policy.Id);
        }
    }

    public void Remove(Team team)
    {
        lock (_gate)
        {
            _teams.Remove(team.Id);
        }
    }

    public void MakeDue(string incidentId, DateTime dueAt)
    {
        lock (_gate)
        {
            _escalations[incidentId].NextEscalationAt = dueAt;
        }
    }

    public Task EnsureIndexesAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> HasTeamsAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_teams.Count > 0);
        }
    }

    public async Task SeedDemoDataAsync(DateTime now, CancellationToken cancellationToken)
    {
        if (await HasTeamsAsync(cancellationToken))
        {
            return;
        }

        var demo = DemoDataFactory.Create(now);
        foreach (var user in demo.Users)
        {
            Add(user);
        }

        Add(demo.Team);
        Add(demo.Policy);
        Add(demo.Schedule);
    }

    public Task<IReadOnlyList<UserProfile>> GetUsersAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<UserProfile>>(_users.Values.ToArray());
        }
    }

    public Task<UserProfile?> GetUserAsync(string userId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _users.TryGetValue(userId, out var user);
            return Task.FromResult(user);
        }
    }

    public Task<IReadOnlyList<Team>> GetTeamsAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Team>>(_teams.Values.OrderBy(item => item.Id).ToArray());
        }
    }

    public Task<Team?> GetTeamAsync(string teamId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _teams.TryGetValue(teamId, out var team);
            return Task.FromResult(team);
        }
    }

    public Task<IReadOnlyList<EscalationPolicy>> GetPoliciesAsync(
        string teamId,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<EscalationPolicy>>(
                _policies.Values.Where(item => item.TeamId == teamId).OrderBy(item => item.Id).ToArray());
        }
    }

    public Task<IReadOnlyList<Schedule>> GetSchedulesAsync(
        string teamId,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<Schedule>>(
                _schedules.Values.Where(item => item.TeamId == teamId).ToArray());
        }
    }

    public Task CreateScheduleAsync(Schedule schedule, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _schedules.Add(schedule.Id, schedule);
            return Task.CompletedTask;
        }
    }

    public Task<(EscalationState State, bool Created)> CreateEscalationIfAbsentAsync(
        EscalationState state,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_escalations.TryGetValue(state.IncidentId, out var existing))
            {
                return Task.FromResult((existing, false));
            }

            _escalations.Add(state.IncidentId, state);
            return Task.FromResult((state, true));
        }
    }

    public Task<EscalationState?> GetEscalationAsync(string incidentId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _escalations.TryGetValue(incidentId, out var state);
            return Task.FromResult(state);
        }
    }

    public Task<IReadOnlyList<EscalationState>> GetDueEscalationsAsync(
        DateTime now,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<EscalationState>>(
                _escalations.Values.Where(item =>
                    item.Status == EscalationStatus.Active &&
                    item.NextEscalationAt.HasValue &&
                    item.NextEscalationAt.Value <= now).ToArray());
        }
    }

    public Task<EscalationState?> TryAdvanceEscalationAsync(
        string incidentId,
        int expectedLevel,
        DateTime dueAt,
        int nextLevel,
        DateTime? nextEscalationAt,
        EscalationStatus status,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_escalations.TryGetValue(incidentId, out var state) ||
                state.Status != EscalationStatus.Active ||
                state.CurrentLevel != expectedLevel ||
                !state.NextEscalationAt.HasValue ||
                state.NextEscalationAt.Value > dueAt)
            {
                return Task.FromResult<EscalationState?>(null);
            }

            state.CurrentLevel = nextLevel;
            state.NextEscalationAt = nextEscalationAt;
            state.Status = status;
            return Task.FromResult<EscalationState?>(state);
        }
    }

    public Task<EscalationState?> ForceAdvanceEscalationAsync(
        string incidentId,
        int expectedLevel,
        int nextLevel,
        DateTime? nextEscalationAt,
        EscalationStatus status,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_escalations.TryGetValue(incidentId, out var state) ||
                state.CurrentLevel != expectedLevel)
            {
                return Task.FromResult<EscalationState?>(null);
            }

            state.CurrentLevel = nextLevel;
            state.NextEscalationAt = nextEscalationAt;
            state.Status = status;
            return Task.FromResult<EscalationState?>(state);
        }
    }

    public Task<bool> StopEscalationAsync(string incidentId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_escalations.TryGetValue(incidentId, out var state) ||
                state.Status != EscalationStatus.Active)
            {
                return Task.FromResult(false);
            }

            state.Status = EscalationStatus.Stopped;
            state.NextEscalationAt = null;
            return Task.FromResult(true);
        }
    }

    public Task<bool> CheckHealthAsync(CancellationToken cancellationToken)
    {
        if (HealthException is not null)
        {
            throw HealthException;
        }

        return Task.FromResult(IsHealthy);
    }
}
