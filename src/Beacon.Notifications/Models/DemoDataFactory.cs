namespace Beacon.Notifications.Models;

public sealed record DemoData(
    IReadOnlyList<UserProfile> Users,
    Team Team,
    EscalationPolicy Policy,
    Schedule Schedule);

public static class DemoDataFactory
{
    public static DemoData Create(DateTime now)
    {
        var startsAt = now.Kind == DateTimeKind.Utc ? now : now.ToUniversalTime();
        var users = new[]
        {
            new UserProfile { Id = "ana", Name = "Ana", Email = "ana@example.com" },
            new UserProfile { Id = "bruno", Name = "Bruno", Email = "bruno@example.com" },
            new UserProfile { Id = "carla", Name = "Carla", Email = "carla@example.com" }
        };
        var team = new Team { Id = "platform", Name = "Platform", Services = ["*"] };
        var policy = new EscalationPolicy
        {
            Id = "platform-default",
            TeamId = team.Id,
            Name = "Platform demo policy",
            Levels =
            [
                new EscalationLevel { Level = 1, WaitMinutes = 1 },
                new EscalationLevel { Level = 2, WaitMinutes = 1, UserIds = ["bruno"] },
                new EscalationLevel { Level = 3, WaitMinutes = 1, UserIds = ["carla"] }
            ]
        };
        var schedule = new Schedule
        {
            Id = "platform-demo",
            TeamId = team.Id,
            Name = "Demo on-call",
            Shifts =
            [
                new ScheduleShift
                {
                    UserId = "ana",
                    StartsAt = startsAt,
                    EndsAt = startsAt.AddDays(30)
                }
            ]
        };
        return new DemoData(users, team, policy, schedule);
    }
}
