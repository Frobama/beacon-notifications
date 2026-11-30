using System.Text;
using Beacon.Events.V1;
using Beacon.Notifications.Messaging;
using Beacon.Notifications.Models;
using Beacon.Notifications.Services;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NATS.Client.Core;
using NotificationsContract = Beacon.Notifications.V1;
using Xunit;

namespace Beacon.Notifications.Tests;

public sealed class NotificationRequestHandlerTests
{
    [Fact]
    public async Task ListsTeamsPoliciesAndSchedulesAsCanonicalProtobufJson()
    {
        var repository = CreateRepository(DateTime.UtcNow);
        var (handler, connection, replies) = CreateHandler(repository);

        await handler.HandleTeamsAsync(CreateMessage(
            connection.Object,
            "notifications.teams.list",
            "{}"), CancellationToken.None);
        await handler.HandlePoliciesAsync(CreateMessage(
            connection.Object,
            "notifications.policies.list",
            ProtobufJson.Format(new NotificationsContract.ListPoliciesRequest { TeamId = "platform" })),
            CancellationToken.None);
        await handler.HandleSchedulesAsync(CreateMessage(
            connection.Object,
            "notifications.schedules.list",
            ProtobufJson.Format(new NotificationsContract.ListSchedulesRequest { TeamId = "platform" })),
            CancellationToken.None);

        Assert.Equal(3, replies.Count);
        var teams = NotificationsContract.ListTeamsResponse.Parser.ParseJson(Encoding.UTF8.GetString(replies[0].Payload));
        Assert.Equal("platform", Assert.Single(teams.Teams).Id);
        var policies = NotificationsContract.ListPoliciesResponse.Parser.ParseJson(Encoding.UTF8.GetString(replies[1].Payload));
        Assert.Equal(3, Assert.Single(policies.Policies).Levels.Count);
        var schedules = NotificationsContract.ListSchedulesResponse.Parser.ParseJson(Encoding.UTF8.GetString(replies[2].Payload));
        Assert.Equal("ana", Assert.Single(Assert.Single(schedules.Schedules).Shifts).UserId);
    }

    [Fact]
    public async Task GetsOnCallAndCreatesAValidSchedule()
    {
        var repository = CreateRepository(DateTime.UtcNow);
        var (handler, connection, replies) = CreateHandler(repository);
        var at = DateTime.UtcNow.AddMinutes(1);

        await handler.HandleOnCallAsync(CreateMessage(
            connection.Object,
            "notifications.oncall.get",
            ProtobufJson.Format(new NotificationsContract.GetOnCallRequest
            {
                TeamId = "platform",
                At = Timestamp.FromDateTime(at)
            })), CancellationToken.None);

        var startsAt = Timestamp.FromDateTime(at.AddDays(31));
        var endsAt = Timestamp.FromDateTime(at.AddDays(32));
        await handler.HandleCreateScheduleAsync(CreateMessage(
            connection.Object,
            "notifications.schedule.create",
            ProtobufJson.Format(new NotificationsContract.CreateScheduleRequest
            {
                TeamId = "platform",
                Name = "New schedule",
                Shifts =
                {
                    new NotificationsContract.ScheduleShift
                    {
                        UserId = "ana",
                        StartsAt = startsAt,
                        EndsAt = endsAt
                    }
                }
            })), CancellationToken.None);

        var onCall = NotificationsContract.GetOnCallResponse.Parser.ParseJson(Encoding.UTF8.GetString(replies[0].Payload));
        Assert.Equal("ana", Assert.Single(onCall.Users).UserId);
        var created = NotificationsContract.CreateScheduleResponse.Parser.ParseJson(Encoding.UTF8.GetString(replies[1].Payload));
        Assert.Equal("New schedule", created.Schedule.Name);
        Assert.Equal(2, (await repository.GetSchedulesAsync("platform", CancellationToken.None)).Count);
    }

    [Theory]
    [InlineData("notifications.policies.list", "{\"teamId\":\"missing\"}", "NOT_FOUND")]
    [InlineData("notifications.schedule.create", "{\"teamId\":\"platform\",\"name\":\"empty\"}", "INVALID_ARGUMENT")]
    [InlineData("notifications.schedule.create", "{\"teamId\":\"platform\",\"name\":\"bad\",\"shifts\":[{\"userId\":\"ana\",\"startsAt\":\"2026-01-02T00:00:00Z\",\"endsAt\":\"2026-01-01T00:00:00Z\"}]}", "INVALID_ARGUMENT")]
    [InlineData("notifications.schedule.create", "{\"teamId\":\"platform\",\"shifts\":[{\"userId\":\"ana\",\"startsAt\":\"2026-01-01T00:00:00Z\",\"endsAt\":\"2026-01-02T00:00:00Z\"}]}", "INVALID_ARGUMENT")]
    [InlineData("notifications.schedule.create", "{\"teamId\":\"platform\",\"name\":\"missing-time\",\"shifts\":[{\"userId\":\"ana\"}]}", "INVALID_ARGUMENT")]
    public async Task ReturnsTypedErrorsAndAnEmptyReply(
        string subject,
        string requestJson,
        string expectedError)
    {
        var repository = CreateRepository(DateTime.UtcNow);
        var (handler, connection, replies) = CreateHandler(repository);
        var message = CreateMessage(connection.Object, subject, requestJson);

        await InvokeAsync(handler, subject, message);

        var reply = Assert.Single(replies);
        Assert.Empty(reply.Payload);
        Assert.Equal(expectedError, reply.Headers?["Beacon-Error-Code"].ToString());
        Assert.False(string.IsNullOrWhiteSpace(reply.Headers?["Beacon-Error-Message"].ToString()));
    }

    [Fact]
    public async Task RejectsMalformedJsonAndIgnoresMessagesWithoutReplySubject()
    {
        var repository = CreateRepository(DateTime.UtcNow);
        var (handler, connection, replies) = CreateHandler(repository);

        await handler.HandleTeamsAsync(
            CreateMessage(connection.Object, "notifications.teams.list", "{bad"),
            CancellationToken.None);
        await handler.HandleTeamsAsync(
            new NatsMsg<byte[]> { Subject = "notifications.teams.list", Data = Encoding.UTF8.GetBytes("{}") },
            CancellationToken.None);

        var reply = Assert.Single(replies);
        Assert.Equal("INVALID_ARGUMENT", reply.Headers?["Beacon-Error-Code"].ToString());
    }

    [Fact]
    public async Task ForceEscalationReturnsNotFoundForUnknownIncident()
    {
        var repository = CreateRepository(DateTime.UtcNow);
        var (handler, connection, replies) = CreateHandler(repository);

        await handler.HandleForceEscalationAsync(CreateMessage(
            connection.Object,
            "notifications.escalation.force",
            "{\"incidentId\":\"missing\"}"), CancellationToken.None);

        var reply = Assert.Single(replies);
        Assert.Empty(reply.Payload);
        Assert.Equal("NOT_FOUND", reply.Headers?["Beacon-Error-Code"].ToString());
    }

    private static async Task InvokeAsync(
        NotificationRequestHandler handler,
        string subject,
        NatsMsg<byte[]> message)
    {
        switch (subject)
        {
            case "notifications.policies.list":
                await handler.HandlePoliciesAsync(message, CancellationToken.None);
                break;
            case "notifications.schedule.create":
                await handler.HandleCreateScheduleAsync(message, CancellationToken.None);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(subject));
        }
    }

    private static (NotificationRequestHandler Handler, Mock<INatsConnection> Connection, List<Reply> Replies)
        CreateHandler(InMemoryNotificationRepository repository)
    {
        var replies = new List<Reply>();
        var connection = new Mock<INatsConnection>();
        connection
            .Setup(client => client.PublishAsync(
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<NatsHeaders?>(),
                It.IsAny<string?>(),
                It.IsAny<INatsSerialize<byte[]>?>(),
                It.IsAny<NatsPubOpts?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, byte[], NatsHeaders?, string?, INatsSerialize<byte[]>?, NatsPubOpts?, CancellationToken>(
                (_, payload, headers, _, _, _, _) => replies.Add(new Reply(payload, headers)))
            .Returns(ValueTask.CompletedTask);
        var handler = new NotificationRequestHandler(
            repository,
            new OnCallService(repository),
            new EscalationService(
                repository,
                new OnCallService(repository),
                new NullChannel(),
                new NullPublisher(),
                NullLogger<EscalationService>.Instance),
            NullLogger<NotificationRequestHandler>.Instance);
        return (handler, connection, replies);
    }

    private static NatsMsg<byte[]> CreateMessage(
        INatsConnection connection,
        string subject,
        string json) =>
        new()
        {
            Subject = subject,
            ReplyTo = "reply.subject",
            Data = Encoding.UTF8.GetBytes(json),
            Connection = connection
        };

    private static InMemoryNotificationRepository CreateRepository(DateTime now)
    {
        var repository = new InMemoryNotificationRepository();
        var demo = DemoDataFactory.Create(now);
        foreach (var user in demo.Users)
        {
            repository.Add(user);
        }

        repository.Add(demo.Team);
        repository.Add(demo.Policy);
        repository.Add(demo.Schedule);
        return repository;
    }

    private sealed record Reply(byte[] Payload, NatsHeaders? Headers);

    private sealed class NullChannel : Beacon.Notifications.Channels.INotificationChannel
    {
        public string Name => "log";

        public Task<bool> SendAsync(string message, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class NullPublisher : INotificationEventPublisher
    {
        public Task PublishNotificationSentAsync(
            string incidentId,
            OnCallPerson recipient,
            string channel,
            bool success,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task PublishEscalationTriggeredAsync(
            string incidentId,
            int fromLevel,
            int toLevel,
            IReadOnlyCollection<OnCallPerson> recipients,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
