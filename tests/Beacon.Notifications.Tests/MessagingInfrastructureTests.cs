using System.Text;
using System.Text.Json;
using Beacon.Notifications.Messaging;
using Beacon.Notifications.Models;
using Beacon.Notifications.Persistence;
using Beacon.Notifications.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NATS.Client.Core;
using Xunit;

namespace Beacon.Notifications.Tests;

public sealed class MessagingInfrastructureTests
{
    [Fact]
    public async Task PublishesNotificationAndEscalationEventsAsCanonicalProtobufJson()
    {
        var published = new List<(string Subject, string Json)>();
        var connection = CreateConnection(published);
        var publisher = new NatsNotificationEventPublisher(
            connection.Object,
            NullLogger<NatsNotificationEventPublisher>.Instance);
        var recipient = new OnCallPerson("ana", "Ana", "ana@example.com", 2);

        await publisher.PublishNotificationSentAsync(
            "incident-1",
            recipient,
            "log",
            true,
            CancellationToken.None);
        await publisher.PublishEscalationTriggeredAsync(
            "incident-1",
            1,
            2,
            [recipient],
            CancellationToken.None);

        Assert.Equal(
            new[] { "notification.sent", "escalation.triggered" },
            published.Select(message => message.Subject));
        using var notification = JsonDocument.Parse(published[0].Json);
        Assert.Equal("incident-1", notification.RootElement.GetProperty("incidentId").GetString());
        Assert.Equal("ana", notification.RootElement.GetProperty("userId").GetString());
        Assert.True(notification.RootElement.GetProperty("success").GetBoolean());
        using var escalation = JsonDocument.Parse(published[1].Json);
        Assert.Equal(1, escalation.RootElement.GetProperty("fromLevel").GetInt32());
        Assert.Equal(2, escalation.RootElement.GetProperty("toLevel").GetInt32());
        Assert.Equal(
            "ana",
            escalation.RootElement.GetProperty("notifiedUserIds")[0].GetString());
    }

    [Fact]
    public async Task LogsNatsPublishFailureWithoutFailingIncidentProcessing()
    {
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
            .ThrowsAsync(new NatsException("NATS unavailable"));
        var publisher = new NatsNotificationEventPublisher(
            connection.Object,
            NullLogger<NatsNotificationEventPublisher>.Instance);

        await publisher.PublishNotificationSentAsync(
            "incident-1",
            new OnCallPerson("ana", "Ana", "", 1),
            "log",
            false,
            CancellationToken.None);
    }

    [Fact]
    public async Task EscalationWorkerStartsAndStopsWithoutLeavingItsPollingTaskRunning()
    {
        var repository = new InMemoryNotificationRepository();
        var demo = DemoDataFactory.Create(DateTime.UtcNow);
        foreach (var user in demo.Users)
        {
            repository.Add(user);
        }

        repository.Add(demo.Team);
        repository.Add(demo.Policy);
        repository.Add(demo.Schedule);
        var service = new EscalationService(
            repository,
            new OnCallService(repository),
            new NoOpChannel(),
            new NoOpPublisher(),
            NullLogger<EscalationService>.Instance);
        var worker = new EscalationWorker(
            repository,
            service,
            new GracefulMessageProcessor(TimeSpan.FromSeconds(1)),
            Options.Create(new EscalationSettings { PollIntervalSeconds = 1 }),
            NullLogger<EscalationWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.True(worker.ExecuteTask?.IsCompleted);
    }

    [Fact]
    public async Task SeederDoesNotReplaceExistingTeams()
    {
        var repository = new InMemoryNotificationRepository();
        repository.Add(new Team { Id = "existing", Name = "Existing team" });
        var seeder = new DemoDataSeeder(repository, NullLogger<DemoDataSeeder>.Instance);

        await seeder.StartAsync(CancellationToken.None);
        await seeder.ExecuteTask!;

        Assert.Equal("existing", Assert.Single(await repository.GetTeamsAsync(CancellationToken.None)).Id);
        Assert.Empty(await repository.GetUsersAsync(CancellationToken.None));
        await seeder.StopAsync(CancellationToken.None);
    }

    private static Mock<INatsConnection> CreateConnection(List<(string Subject, string Json)> published)
    {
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
                (subject, payload, _, _, _, _, _) =>
                    published.Add((subject, Encoding.UTF8.GetString(payload))))
            .Returns(ValueTask.CompletedTask);
        return connection;
    }

    private sealed class NoOpChannel : Beacon.Notifications.Channels.INotificationChannel
    {
        public string Name => "log";

        public Task<bool> SendAsync(string message, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class NoOpPublisher : INotificationEventPublisher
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
