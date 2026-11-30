using Beacon.Notifications.Models;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Beacon.Notifications.Persistence;

public sealed class MongoNotificationRepository : INotificationRepository
{
    private readonly IMongoDatabase _database;
    private readonly IMongoCollection<UserProfile> _users;
    private readonly IMongoCollection<Team> _teams;
    private readonly IMongoCollection<Schedule> _schedules;
    private readonly IMongoCollection<EscalationPolicy> _policies;
    private readonly IMongoCollection<EscalationState> _escalations;

    public MongoNotificationRepository(IMongoDatabase database)
    {
        _database = database;
        _users = database.GetCollection<UserProfile>("users");
        _teams = database.GetCollection<Team>("teams");
        _schedules = database.GetCollection<Schedule>("schedules");
        _policies = database.GetCollection<EscalationPolicy>("escalation_policies");
        _escalations = database.GetCollection<EscalationState>("escalation_states");
    }

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken)
    {
        await _schedules.Indexes.CreateOneAsync(
            new CreateIndexModel<Schedule>(Builders<Schedule>.IndexKeys.Ascending(item => item.TeamId)),
            cancellationToken: cancellationToken);
        await _policies.Indexes.CreateOneAsync(
            new CreateIndexModel<EscalationPolicy>(Builders<EscalationPolicy>.IndexKeys.Ascending(item => item.TeamId)),
            cancellationToken: cancellationToken);
        await _escalations.Indexes.CreateOneAsync(
            new CreateIndexModel<EscalationState>(
                Builders<EscalationState>.IndexKeys
                    .Ascending(item => item.Status)
                    .Ascending(item => item.NextEscalationAt)),
            cancellationToken: cancellationToken);
    }

    public Task<bool> HasTeamsAsync(CancellationToken cancellationToken) =>
        _teams.Find(Builders<Team>.Filter.Empty).Limit(1).AnyAsync(cancellationToken);

    public async Task SeedDemoDataAsync(DateTime now, CancellationToken cancellationToken)
    {
        if (await HasTeamsAsync(cancellationToken))
        {
            return;
        }

        var demo = DemoDataFactory.Create(now);
        foreach (var user in demo.Users)
        {
            await _users.ReplaceOneAsync(
                item => item.Id == user.Id,
                user,
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
        }

        await _teams.ReplaceOneAsync(
            item => item.Id == demo.Team.Id,
            demo.Team,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
        await _policies.ReplaceOneAsync(
            item => item.Id == demo.Policy.Id,
            demo.Policy,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
        await _schedules.ReplaceOneAsync(
            item => item.Id == demo.Schedule.Id,
            demo.Schedule,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    public async Task<IReadOnlyList<UserProfile>> GetUsersAsync(CancellationToken cancellationToken) =>
        await _users.Find(Builders<UserProfile>.Filter.Empty).ToListAsync(cancellationToken);

    public async Task<UserProfile?> GetUserAsync(string userId, CancellationToken cancellationToken) =>
        await _users.Find(item => item.Id == userId).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<Team>> GetTeamsAsync(CancellationToken cancellationToken) =>
        await _teams.Find(Builders<Team>.Filter.Empty).SortBy(item => item.Id).ToListAsync(cancellationToken);

    public async Task<Team?> GetTeamAsync(string teamId, CancellationToken cancellationToken) =>
        await _teams.Find(item => item.Id == teamId).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<EscalationPolicy>> GetPoliciesAsync(
        string teamId,
        CancellationToken cancellationToken) =>
        await _policies.Find(item => item.TeamId == teamId).SortBy(item => item.Id).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Schedule>> GetSchedulesAsync(
        string teamId,
        CancellationToken cancellationToken) =>
        await _schedules.Find(item => item.TeamId == teamId).SortBy(item => item.Id).ToListAsync(cancellationToken);

    public Task CreateScheduleAsync(Schedule schedule, CancellationToken cancellationToken) =>
        _schedules.InsertOneAsync(schedule, cancellationToken: cancellationToken);

    public async Task<(EscalationState State, bool Created)> CreateEscalationIfAbsentAsync(
        EscalationState state,
        CancellationToken cancellationToken)
    {
        var filter = Builders<EscalationState>.Filter.Eq(item => item.IncidentId, state.IncidentId);
        var update = Builders<EscalationState>.Update
            .SetOnInsert(item => item.IncidentId, state.IncidentId)
            .SetOnInsert(item => item.TeamId, state.TeamId)
            .SetOnInsert(item => item.Service, state.Service)
            .SetOnInsert(item => item.Title, state.Title)
            .SetOnInsert(item => item.Severity, state.Severity)
            .SetOnInsert(item => item.PolicyId, state.PolicyId)
            .SetOnInsert(item => item.CurrentLevel, state.CurrentLevel)
            .SetOnInsert(item => item.NextEscalationAt, state.NextEscalationAt)
            .SetOnInsert(item => item.Status, state.Status);

        try
        {
            var previous = await _escalations.FindOneAndUpdateAsync(
                filter,
                update,
                new FindOneAndUpdateOptions<EscalationState>
                {
                    IsUpsert = true,
                    ReturnDocument = ReturnDocument.Before
                },
                cancellationToken);
            if (previous is not null)
            {
                return (previous, false);
            }

            var created = await _escalations.Find(filter).SingleAsync(cancellationToken);
            return (created, true);
        }
        catch (MongoWriteException exception) when (
            exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            var existing = await _escalations.Find(filter).FirstOrDefaultAsync(cancellationToken);
            if (existing is null)
            {
                throw;
            }

            return (existing, false);
        }
    }

    public async Task<EscalationState?> GetEscalationAsync(string incidentId, CancellationToken cancellationToken) =>
        await _escalations.Find(item => item.IncidentId == incidentId).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<EscalationState>> GetDueEscalationsAsync(
        DateTime now,
        CancellationToken cancellationToken)
    {
        var filter = Builders<EscalationState>.Filter.Eq(item => item.Status, EscalationStatus.Active) &
                     Builders<EscalationState>.Filter.Ne(item => item.NextEscalationAt, null) &
                     Builders<EscalationState>.Filter.Lte(item => item.NextEscalationAt, now);
        return await _escalations.Find(filter).ToListAsync(cancellationToken);
    }

    public async Task<EscalationState?> TryAdvanceEscalationAsync(
        string incidentId,
        int expectedLevel,
        DateTime dueAt,
        int nextLevel,
        DateTime? nextEscalationAt,
        EscalationStatus status,
        CancellationToken cancellationToken)
    {
        var filter = Builders<EscalationState>.Filter.Eq(item => item.IncidentId, incidentId) &
                     Builders<EscalationState>.Filter.Eq(item => item.Status, EscalationStatus.Active) &
                     Builders<EscalationState>.Filter.Eq(item => item.CurrentLevel, expectedLevel) &
                     Builders<EscalationState>.Filter.Ne(item => item.NextEscalationAt, null) &
                     Builders<EscalationState>.Filter.Lte(item => item.NextEscalationAt, dueAt);
        var update = Builders<EscalationState>.Update
            .Set(item => item.CurrentLevel, nextLevel)
            .Set(item => item.NextEscalationAt, nextEscalationAt)
            .Set(item => item.Status, status);
        return await _escalations.FindOneAndUpdateAsync(
            filter,
            update,
            new FindOneAndUpdateOptions<EscalationState> { ReturnDocument = ReturnDocument.After },
            cancellationToken);
    }

    public async Task<EscalationState?> ForceAdvanceEscalationAsync(
        string incidentId,
        int expectedLevel,
        int nextLevel,
        DateTime? nextEscalationAt,
        EscalationStatus status,
        CancellationToken cancellationToken)
    {
        var filter = Builders<EscalationState>.Filter.Eq(item => item.IncidentId, incidentId) &
                     Builders<EscalationState>.Filter.Eq(item => item.CurrentLevel, expectedLevel);
        var update = Builders<EscalationState>.Update
            .Set(item => item.CurrentLevel, nextLevel)
            .Set(item => item.NextEscalationAt, nextEscalationAt)
            .Set(item => item.Status, status);
        return await _escalations.FindOneAndUpdateAsync(
            filter,
            update,
            new FindOneAndUpdateOptions<EscalationState> { ReturnDocument = ReturnDocument.After },
            cancellationToken);
    }

    public async Task<bool> StopEscalationAsync(string incidentId, CancellationToken cancellationToken)
    {
        var filter = Builders<EscalationState>.Filter.Eq(item => item.IncidentId, incidentId) &
                     Builders<EscalationState>.Filter.Eq(item => item.Status, EscalationStatus.Active);
        var update = Builders<EscalationState>.Update
            .Set(item => item.Status, EscalationStatus.Stopped)
            .Set(item => item.NextEscalationAt, null);
        var result = await _escalations.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);
        return result.ModifiedCount == 1;
    }

    public async Task<bool> CheckHealthAsync(CancellationToken cancellationToken)
    {
        var command = new BsonDocument("ping", 1);
        await _database.RunCommandAsync<BsonDocument>(command, cancellationToken: cancellationToken);
        return true;
    }
}
