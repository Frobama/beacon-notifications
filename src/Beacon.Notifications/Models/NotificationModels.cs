using Beacon.Common.V1;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Beacon.Notifications.Models;

public sealed class UserProfile
{
    [BsonId]
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Email { get; set; } = "";
}

public sealed class Team
{
    [BsonId]
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public List<string> Services { get; set; } = [];
}

public sealed class Schedule
{
    [BsonId]
    public string Id { get; set; } = "";

    public string TeamId { get; set; } = "";

    public string Name { get; set; } = "";

    public List<ScheduleShift> Shifts { get; set; } = [];
}

public sealed class ScheduleShift
{
    public string UserId { get; set; } = "";

    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime StartsAt { get; set; }

    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime EndsAt { get; set; }
}

public sealed class EscalationPolicy
{
    [BsonId]
    public string Id { get; set; } = "";

    public string TeamId { get; set; } = "";

    public string Name { get; set; } = "";

    public List<EscalationLevel> Levels { get; set; } = [];
}

public sealed class EscalationLevel
{
    public int Level { get; set; }

    public int WaitMinutes { get; set; }

    public List<string> UserIds { get; set; } = [];
}

public sealed class EscalationState
{
    [BsonId]
    public string IncidentId { get; set; } = "";

    public string TeamId { get; set; } = "";

    public string Service { get; set; } = "";

    public string Title { get; set; } = "";

    public Severity Severity { get; set; }

    public string PolicyId { get; set; } = "";

    public int CurrentLevel { get; set; }

    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime? NextEscalationAt { get; set; }

    [BsonRepresentation(BsonType.String)]
    public EscalationStatus Status { get; set; } = EscalationStatus.Active;
}

public enum EscalationStatus
{
    Active,
    Stopped,
    Exhausted
}

public sealed record OnCallPerson(string UserId, string Name, string Email, int Level);

public sealed record EscalationResult(int PreviousLevel, int CurrentLevel, EscalationStatus Status);
