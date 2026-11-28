using Beacon.Notifications.Models;
using Beacon.Notifications.Persistence;

namespace Beacon.Notifications.Services;

public sealed class OnCallService(INotificationRepository repository)
{
    public async Task<Team?> ResolveTeamForServiceAsync(string service, CancellationToken cancellationToken)
    {
        var teams = await repository.GetTeamsAsync(cancellationToken);
        return teams.FirstOrDefault(team => team.Services.Contains(service, StringComparer.Ordinal))
               ?? teams.FirstOrDefault(team => team.Services.Contains("*", StringComparer.Ordinal));
    }

    public async Task<IReadOnlyList<OnCallPerson>> GetOnCallAsync(
        string teamId,
        DateTime at,
        CancellationToken cancellationToken)
    {
        var team = await repository.GetTeamAsync(teamId, cancellationToken)
                   ?? throw new KeyNotFoundException($"Team '{teamId}' was not found.");
        var schedules = await repository.GetSchedulesAsync(team.Id, cancellationToken);
        var activeUserIds = schedules
            .SelectMany(schedule => schedule.Shifts)
            .Where(shift => shift.StartsAt <= at && at < shift.EndsAt)
            .Select(shift => shift.UserId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return await ResolvePeopleAsync(activeUserIds, 1, cancellationToken);
    }

    public async Task<IReadOnlyList<OnCallPerson>> GetLevelRecipientsAsync(
        Team team,
        EscalationPolicy policy,
        int level,
        DateTime at,
        CancellationToken cancellationToken)
    {
        if (level == 1)
        {
            return await GetOnCallAsync(team.Id, at, cancellationToken);
        }

        var userIds = policy.Levels
            .Where(item => item.Level == level)
            .SelectMany(item => item.UserIds)
            .Distinct(StringComparer.Ordinal);
        return await ResolvePeopleAsync(userIds, level, cancellationToken);
    }

    private async Task<IReadOnlyList<OnCallPerson>> ResolvePeopleAsync(
        IEnumerable<string> userIds,
        int level,
        CancellationToken cancellationToken)
    {
        var users = await repository.GetUsersAsync(cancellationToken);
        var usersById = users.ToDictionary(item => item.Id, StringComparer.Ordinal);
        return userIds
            .Distinct(StringComparer.Ordinal)
            .Select(userId => usersById.TryGetValue(userId, out var user)
                ? new OnCallPerson(userId, user.Name, user.Email, level)
                : new OnCallPerson(userId, userId, "", level))
            .ToArray();
    }
}
