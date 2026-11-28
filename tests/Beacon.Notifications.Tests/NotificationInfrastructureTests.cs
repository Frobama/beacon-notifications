using Beacon.Notifications.Channels;
using Beacon.Notifications.Messaging;
using Beacon.Notifications.Models;
using Beacon.Notifications.Persistence;
using Beacon.Notifications.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Xunit;

namespace Beacon.Notifications.Tests;

public sealed class NotificationInfrastructureTests
{
    [Fact]
    public async Task HealthEndpointsReportLivenessAndReadinessDependencies()
    {
        await using var app = await CreateHealthAppAsync(
            databaseHealthy: true,
            natsHealthy: true);
        var client = app.GetTestClient();

        var live = await client.GetAsync("/livez");
        var ready = await client.GetAsync("/readyz");

        Assert.Equal(System.Net.HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("alive", await live.Content.ReadAsStringAsync());
        Assert.Equal(System.Net.HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("ready", await ready.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false, true, "MongoDB")]
    [InlineData(true, false, "NATS")]
    [InlineData(false, false, "MongoDB, NATS")]
    public async Task ReadinessFailsIfEitherDependencyIsUnavailable(
        bool databaseHealthy,
        bool natsHealthy,
        string expectedDependencies)
    {
        await using var app = await CreateHealthAppAsync(databaseHealthy, natsHealthy);
        var response = await app.GetTestClient().GetAsync("/readyz");

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(
            $"unavailable: {expectedDependencies}",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task NatsHealthProbeReportsClosedConnectionAsNotReady()
    {
        await using var connection = new NatsConnection(new NatsOpts { Url = "nats://localhost:4222" });
        var probe = new NatsHealthProbe(connection, NullLogger<NatsHealthProbe>.Instance);

        Assert.False(await probe.CheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ReadinessProbeReportsBothDependenciesWhenChecksThrow()
    {
        var repository = new InMemoryNotificationRepository
        {
            HealthException = new InvalidOperationException("database failure")
        };
        var probe = new ReadinessProbe(
            repository,
            new ThrowingNatsHealthProbe(),
            NullLogger<ReadinessProbe>.Instance);

        var result = await probe.CheckAsync(CancellationToken.None);

        Assert.False(result.Ready);
        Assert.Equal(new[] { "MongoDB", "NATS" }, result.UnavailableDependencies);
    }

    [Fact]
    public async Task NatsHealthProbeReportsPingFailuresAsNotReady()
    {
        var connection = new Moq.Mock<INatsConnection>();
        connection.SetupGet(client => client.ConnectionState).Returns(NatsConnectionState.Open);
        connection
            .Setup(client => client.PingAsync(Moq.It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<TimeSpan>(
                Task.FromException<TimeSpan>(new NatsException("NATS ping failed"))));
        var probe = new NatsHealthProbe(connection.Object, NullLogger<NatsHealthProbe>.Instance);

        Assert.False(await probe.CheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task InFlightMessageCanFinishAfterShutdownStarts()
    {
        var processor = new GracefulMessageProcessor(TimeSpan.FromSeconds(1));
        using var shutdown = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var processing = processor.ProcessAsync(
            async _ =>
            {
                started.SetResult();
                await finish.Task;
            },
            shutdown.Token);
        await started.Task;
        shutdown.Cancel();

        Assert.False(processing.IsCompleted);
        finish.SetResult();
        await processing;
    }

    [Fact]
    public async Task InFlightMessageIsCancelledAfterConfiguredDrainDeadline()
    {
        var processor = new GracefulMessageProcessor(TimeSpan.FromMilliseconds(50));
        using var shutdown = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processing = processor.ProcessAsync(
            async cancellationToken =>
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
            shutdown.Token);
        await started.Task;
        shutdown.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
    }

    [Fact]
    public async Task TwoEscalationWorkersAdvanceAndNotifyOnlyOnceForTheSameIncident()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var firstChannel = new RecordingChannel();
        var secondChannel = new RecordingChannel();
        var firstPublisher = new RecordingPublisher();
        var secondPublisher = new RecordingPublisher();
        var opened = new Beacon.Events.V1.IncidentOpened
        {
            IncidentId = "shared-incident",
            Title = "Checkout unavailable",
            Service = "checkout-api",
            Severity = Beacon.Common.V1.Severity.Critical
        };
        var first = CreateService(repository, firstChannel, firstPublisher);
        var second = CreateService(repository, secondChannel, secondPublisher);

        await first.HandleIncidentOpenedAsync(opened, CancellationToken.None);
        var dueAt = DateTime.UtcNow.AddMinutes(2);
        repository.MakeDue(opened.IncidentId, dueAt);
        await Task.WhenAll(
            first.ProcessDueEscalationAsync(opened.IncidentId, dueAt, CancellationToken.None),
            second.ProcessDueEscalationAsync(opened.IncidentId, dueAt, CancellationToken.None));

        Assert.Equal(
            2,
            (await repository.GetEscalationAsync(opened.IncidentId, CancellationToken.None))?.CurrentLevel);
        Assert.Single(firstPublisher.Escalations.Concat(secondPublisher.Escalations));
        Assert.Single(
            firstChannel.Messages.Concat(secondChannel.Messages),
            message => message.Contains("Bruno"));
    }

    [Fact]
    public async Task DemoDataSeederCreatesDemoDataOnlyWhenTeamsAreMissing()
    {
        var repository = new InMemoryNotificationRepository();
        var seeder = new DemoDataSeeder(repository, NullLogger<DemoDataSeeder>.Instance);

        await seeder.StartAsync(CancellationToken.None);
        await seeder.ExecuteTask!;
        var teamsAfterFirstRun = await repository.GetTeamsAsync(CancellationToken.None);
        await seeder.StopAsync(CancellationToken.None);
        var existingTeamsSeeder = new DemoDataSeeder(repository, NullLogger<DemoDataSeeder>.Instance);
        await existingTeamsSeeder.StartAsync(CancellationToken.None);
        await existingTeamsSeeder.ExecuteTask!;
        var teamsAfterSecondRun = await repository.GetTeamsAsync(CancellationToken.None);
        await existingTeamsSeeder.StopAsync(CancellationToken.None);

        Assert.Equal("platform", Assert.Single(teamsAfterFirstRun).Id);
        Assert.Single(teamsAfterSecondRun);
        Assert.Equal(3, (await repository.GetUsersAsync(CancellationToken.None)).Count);
    }

    private static async Task<WebApplication> CreateHealthAppAsync(bool databaseHealthy, bool natsHealthy)
    {
        var repository = new InMemoryNotificationRepository
        {
            IsHealthy = databaseHealthy
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new ReadinessProbe(
            repository,
            new StaticNatsHealthProbe(natsHealthy),
            NullLogger<ReadinessProbe>.Instance));
        var app = builder.Build();
        app.MapBeaconHealthEndpoints();
        await app.StartAsync();
        return app;
    }

    private static InMemoryNotificationRepository CreateDemoRepository(DateTime now)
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

    private static EscalationService CreateService(
        InMemoryNotificationRepository repository,
        RecordingChannel channel,
        RecordingPublisher publisher) =>
        new(
            repository,
            new OnCallService(repository),
            channel,
            publisher,
            NullLogger<EscalationService>.Instance);

    private sealed class StaticNatsHealthProbe(bool healthy) : INatsHealthProbe
    {
        public Task<bool> CheckAsync(CancellationToken cancellationToken) => Task.FromResult(healthy);
    }

    private sealed class ThrowingNatsHealthProbe : INatsHealthProbe
    {
        public Task<bool> CheckAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("NATS failure");
    }

    private sealed class RecordingChannel : INotificationChannel
    {
        public string Name => "log";

        public List<string> Messages { get; } = [];

        public Task<bool> SendAsync(string message, CancellationToken cancellationToken)
        {
            Messages.Add(message);
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingPublisher : INotificationEventPublisher
    {
        public List<(string IncidentId, int From, int To, IReadOnlyCollection<OnCallPerson> Recipients)> Escalations { get; } = [];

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
            CancellationToken cancellationToken)
        {
            Escalations.Add((incidentId, fromLevel, toLevel, recipients));
            return Task.CompletedTask;
        }
    }
}
