using System.Net;
using System.Text.Json;
using Beacon.Common.V1;
using Beacon.Events.V1;
using Beacon.Notifications.Channels;
using Beacon.Notifications.Messaging;
using Beacon.Notifications.Models;
using Beacon.Notifications.Services;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Beacon.Notifications.Tests;

public sealed class NotificationFlowTests
{
    [Fact]
    public async Task ResolvesExactServiceTeamBeforeWildcard()
    {
        var repository = new InMemoryNotificationRepository();
        repository.Add(new Team { Id = "fallback", Services = ["*"] });
        repository.Add(new Team { Id = "checkout", Services = ["checkout-api"] });
        var service = new OnCallService(repository);

        var result = await service.ResolveTeamForServiceAsync("checkout-api", CancellationToken.None);

        Assert.Equal("checkout", result?.Id);
        Assert.Equal("fallback", (await service.ResolveTeamForServiceAsync("other", CancellationToken.None))?.Id);
    }

    [Fact]
    public async Task ResolvesCalendarUsersAndFallsBackToUserIdWhenMissing()
    {
        var repository = new InMemoryNotificationRepository();
        var now = DateTime.UtcNow;
        repository.Add(new Team { Id = "platform" });
        repository.Add(new UserProfile { Id = "ana", Name = "Ana", Email = "ana@example.com" });
        repository.Add(new Schedule
        {
            Id = "current",
            TeamId = "platform",
            Shifts =
            [
                new ScheduleShift { UserId = "ana", StartsAt = now.AddHours(-1), EndsAt = now.AddHours(1) },
                new ScheduleShift { UserId = "missing-user", StartsAt = now.AddHours(-1), EndsAt = now.AddHours(1) },
                new ScheduleShift { UserId = "later", StartsAt = now.AddHours(1), EndsAt = now.AddHours(2) }
            ]
        });

        var result = await new OnCallService(repository).GetOnCallAsync("platform", now, CancellationToken.None);

        Assert.Equal(new[] { "Ana", "missing-user" }, result.Select(item => item.Name).OrderBy(name => name == "Ana" ? 0 : 1));
        Assert.All(result, item => Assert.Equal(1, item.Level));
    }

    [Fact]
    public async Task EscalatesThroughLevelsAndStopsAfterFinalLevel()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var channel = new FakeNotificationChannel();
        var publisher = new FakeEventPublisher();
        var service = CreateEscalationService(repository, channel, publisher);
        var incident = CreateIncident("incident-1");

        await service.HandleIncidentOpenedAsync(incident, CancellationToken.None);
        Assert.Contains("Ana", Assert.Single(channel.Messages));

        var now = DateTime.UtcNow.AddMinutes(3);
        repository.MakeDue(incident.IncidentId, now);
        await service.ProcessDueEscalationAsync(incident.IncidentId, now, CancellationToken.None);
        Assert.Equal(2, (await repository.GetEscalationAsync(incident.IncidentId, CancellationToken.None))?.CurrentLevel);
        Assert.Contains("Bruno", channel.Messages[^1]);
        Assert.Single(publisher.Escalations);

        now = now.AddMinutes(3);
        repository.MakeDue(incident.IncidentId, now);
        await service.ProcessDueEscalationAsync(incident.IncidentId, now, CancellationToken.None);
        Assert.Equal(3, (await repository.GetEscalationAsync(incident.IncidentId, CancellationToken.None))?.CurrentLevel);
        Assert.Contains("Carla", channel.Messages[^1]);

        now = now.AddMinutes(3);
        repository.MakeDue(incident.IncidentId, now);
        await service.ProcessDueEscalationAsync(incident.IncidentId, now, CancellationToken.None);
        var finalState = await repository.GetEscalationAsync(incident.IncidentId, CancellationToken.None);

        Assert.Equal(EscalationStatus.Exhausted, finalState?.Status);
        Assert.Equal(2, publisher.Escalations.Count);
    }

    [Fact]
    public async Task IgnoresDuplicateOpenEventsAndImmediatelyEscalatesWhenNobodyIsOnCall()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        repository.Add(new Schedule
        {
            Id = "platform-demo",
            TeamId = "platform",
            Name = "Expired shift",
            Shifts =
            [
                new ScheduleShift
                {
                    UserId = "ana",
                    StartsAt = DateTime.UtcNow.AddDays(-3),
                    EndsAt = DateTime.UtcNow.AddDays(-2)
                }
            ]
        });
        var channel = new FakeNotificationChannel();
        var publisher = new FakeEventPublisher();
        var service = CreateEscalationService(repository, channel, publisher);
        var incident = CreateIncident("incident-duplicate");

        await service.HandleIncidentOpenedAsync(incident, CancellationToken.None);
        await service.HandleIncidentOpenedAsync(incident, CancellationToken.None);
        var state = await repository.GetEscalationAsync(incident.IncidentId, CancellationToken.None);

        Assert.Equal(2, state?.CurrentLevel);
        Assert.Contains("Bruno", Assert.Single(channel.Messages));
        Assert.Single(publisher.Escalations);
    }

    [Fact]
    public async Task AcknowledgmentStopsEscalationAndNotifiesChannel()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var channel = new FakeNotificationChannel();
        var service = CreateEscalationService(repository, channel, new FakeEventPublisher());
        await service.HandleIncidentOpenedAsync(CreateIncident("incident-ack"), CancellationToken.None);

        await service.HandleIncidentAcknowledgedAsync(
            new IncidentAcknowledged { IncidentId = "incident-ack" },
            CancellationToken.None);
        var state = await repository.GetEscalationAsync("incident-ack", CancellationToken.None);
        var messageCount = channel.Messages.Count;
        await service.ProcessDueEscalationAsync("incident-ack", DateTime.UtcNow.AddDays(1), CancellationToken.None);

        Assert.Equal(EscalationStatus.Stopped, state?.Status);
        Assert.Contains("acknowledged", channel.Messages[^1]);
        Assert.Equal(messageCount, channel.Messages.Count);
    }

    [Fact]
    public async Task ResolutionStopsEscalation()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var channel = new FakeNotificationChannel();
        var service = CreateEscalationService(repository, channel, new FakeEventPublisher());
        await service.HandleIncidentOpenedAsync(CreateIncident("incident-resolved"), CancellationToken.None);

        await service.HandleIncidentResolvedAsync(
            new IncidentResolved { IncidentId = "incident-resolved" },
            CancellationToken.None);

        Assert.Equal(
            EscalationStatus.Stopped,
            (await repository.GetEscalationAsync("incident-resolved", CancellationToken.None))?.Status);
        Assert.Contains("resolved", channel.Messages[^1]);
    }

    [Fact]
    public async Task ForceEscalationAdvancesOneLevelAndNotifiesNextResponder()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var channel = new FakeNotificationChannel();
        var publisher = new FakeEventPublisher();
        var service = CreateEscalationService(repository, channel, publisher);
        await service.HandleIncidentOpenedAsync(CreateIncident("incident-force"), CancellationToken.None);

        var result = await service.ForceEscalateAsync("incident-force", CancellationToken.None);

        Assert.Equal(1, result.PreviousLevel);
        Assert.Equal(2, result.CurrentLevel);
        Assert.Equal(EscalationStatus.Active, result.Status);
        Assert.Contains("Bruno", channel.Messages[^1]);
        Assert.Contains(publisher.Escalations, item => item.From == 1 && item.To == 2);
        Assert.Equal(
            2,
            (await repository.GetEscalationAsync("incident-force", CancellationToken.None))?.CurrentLevel);
    }

    [Fact]
    public async Task ForceEscalationReactivatesAcknowledgedIncident()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var channel = new FakeNotificationChannel();
        var service = CreateEscalationService(repository, channel, new FakeEventPublisher());
        await service.HandleIncidentOpenedAsync(CreateIncident("incident-force-ack"), CancellationToken.None);
        await service.HandleIncidentAcknowledgedAsync(
            new IncidentAcknowledged { IncidentId = "incident-force-ack" },
            CancellationToken.None);

        var result = await service.ForceEscalateAsync("incident-force-ack", CancellationToken.None);

        Assert.Equal(2, result.CurrentLevel);
        Assert.Equal(EscalationStatus.Active, result.Status);
        Assert.Contains("Bruno", channel.Messages[^1]);
    }

    [Fact]
    public async Task ForceEscalationFailsWhenAtFinalLevel()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var service = CreateEscalationService(repository, new FakeNotificationChannel(), new FakeEventPublisher());
        await service.HandleIncidentOpenedAsync(CreateIncident("incident-force-exhausted"), CancellationToken.None);

        await service.ForceEscalateAsync("incident-force-exhausted", CancellationToken.None);
        await service.ForceEscalateAsync("incident-force-exhausted", CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.ForceEscalateAsync("incident-force-exhausted", CancellationToken.None));
    }

    [Fact]
    public async Task PublishesFailedDeliveryForEachPersonWithoutStoppingEscalation()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var channel = new FakeNotificationChannel { Result = false };
        var publisher = new FakeEventPublisher();
        var service = CreateEscalationService(repository, channel, publisher);

        await service.HandleIncidentOpenedAsync(CreateIncident("incident-undelivered"), CancellationToken.None);

        Assert.Single(publisher.Notifications);
        Assert.False(publisher.Notifications[0].Success);
        Assert.Equal(
            EscalationStatus.Active,
            (await repository.GetEscalationAsync("incident-undelivered", CancellationToken.None))?.Status);
    }

    [Fact]
    public async Task DoesNotCreateEscalationWithoutTeamOrPolicyLevelOne()
    {
        var channel = new FakeNotificationChannel();
        var publisher = new FakeEventPublisher();
        var missingTeamRepository = new InMemoryNotificationRepository();
        var missingTeamService = CreateEscalationService(missingTeamRepository, channel, publisher);
        await missingTeamService.HandleIncidentOpenedAsync(
            CreateIncident("incident-no-team"),
            CancellationToken.None);
        Assert.Null(await missingTeamRepository.GetEscalationAsync("incident-no-team", CancellationToken.None));

        var missingPolicyRepository = new InMemoryNotificationRepository();
        missingPolicyRepository.Add(new Team { Id = "platform", Services = ["*"] });
        var missingPolicyService = CreateEscalationService(missingPolicyRepository, channel, publisher);
        await missingPolicyService.HandleIncidentOpenedAsync(
            CreateIncident("incident-no-policy"),
            CancellationToken.None);
        Assert.Null(await missingPolicyRepository.GetEscalationAsync("incident-no-policy", CancellationToken.None));

        var noLevelOneRepository = CreateDemoRepository(DateTime.UtcNow);
        noLevelOneRepository.Add(new EscalationPolicy
        {
            Id = "invalid-policy",
            TeamId = "platform",
            Levels = [new EscalationLevel { Level = 2, UserIds = ["bruno"] }]
        });
        var noLevelOneService = CreateEscalationService(noLevelOneRepository, channel, publisher);
        await noLevelOneService.HandleIncidentOpenedAsync(
            CreateIncident("incident-no-level-one"),
            CancellationToken.None);
        Assert.Null(await noLevelOneRepository.GetEscalationAsync("incident-no-level-one", CancellationToken.None));
    }

    [Fact]
    public async Task MarksEscalationExhaustedIfItsPolicyWasRemoved()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var demo = DemoDataFactory.Create(DateTime.UtcNow);
        var service = CreateEscalationService(repository, new FakeNotificationChannel(), new FakeEventPublisher());
        await service.HandleIncidentOpenedAsync(CreateIncident("incident-no-policy"), CancellationToken.None);
        repository.MakeDue("incident-no-policy", DateTime.UtcNow.AddMinutes(2));
        repository.Remove(demo.Policy);

        await service.ProcessDueEscalationAsync(
            "incident-no-policy",
            DateTime.UtcNow.AddMinutes(2),
            CancellationToken.None);

        Assert.Equal(
            EscalationStatus.Exhausted,
            (await repository.GetEscalationAsync("incident-no-policy", CancellationToken.None))?.Status);
    }

    [Fact]
    public async Task AtomicLevelUpdateAllowsOnlyOneReplicaToAdvance()
    {
        var repository = CreateDemoRepository(DateTime.UtcNow);
        var state = new EscalationState
        {
            IncidentId = "incident-race",
            TeamId = "platform",
            CurrentLevel = 1,
            NextEscalationAt = DateTime.UtcNow.AddMinutes(-1),
            Status = EscalationStatus.Active
        };
        await repository.CreateEscalationIfAbsentAsync(state, CancellationToken.None);
        var now = DateTime.UtcNow;

        var results = await Task.WhenAll(
            repository.TryAdvanceEscalationAsync(
                state.IncidentId, 1, now, 2, now.AddMinutes(1), EscalationStatus.Active, CancellationToken.None),
            repository.TryAdvanceEscalationAsync(
                state.IncidentId, 1, now, 2, now.AddMinutes(1), EscalationStatus.Active, CancellationToken.None));

        Assert.Equal(1, results.Count(result => result is not null));
    }

    [Fact]
    public void FormatsIncidentWithServiceSeverityLevelAndPeople()
    {
        var message = NotificationMessageFormatter.FormatIncident(
            "incident-1",
            "Checkout is down",
            "checkout-api",
            Severity.Critical,
            2,
            [new OnCallPerson("ana", "Ana", "ana@example.com", 2)]);

        Assert.Contains("CRITICAL", message);
        Assert.Contains("checkout-api", message);
        Assert.Contains("incident-1", message);
        Assert.Contains("nivel 2", message);
        Assert.Contains("Ana", message);
    }

    [Fact]
    public async Task DiscordWebhookUsesContentFieldAndReturnsFalseForHttpErrors()
    {
        var handler = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(handler);
        var channel = CreateWebhookChannel("discord", client);

        var sent = await channel.SendAsync("alert message", CancellationToken.None);
        using var json = JsonDocument.Parse(handler.Body!);

        Assert.True(sent);
        Assert.Equal("alert message", json.RootElement.GetProperty("content").GetString());
        Assert.False(json.RootElement.TryGetProperty("text", out _));

        var failureHandler = new CapturingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var failureClient = new HttpClient(failureHandler);
        var failingChannel = CreateWebhookChannel("slack", failureClient);
        Assert.False(await failingChannel.SendAsync("alert message", CancellationToken.None));
        using var slackJson = JsonDocument.Parse(failureHandler.Body!);
        Assert.True(slackJson.RootElement.TryGetProperty("text", out _));
        Assert.False(slackJson.RootElement.TryGetProperty("content", out _));

        var networkFailureHandler = new CapturingHandler(_ => throw new HttpRequestException("network unavailable"));
        using var networkFailureClient = new HttpClient(networkFailureHandler);
        var networkFailureChannel = CreateWebhookChannel("discord", networkFailureClient);
        Assert.False(await networkFailureChannel.SendAsync("alert message", CancellationToken.None));
    }

    [Fact]
    public void ProtobufJsonRoundTripsCanonicalEnumsAndFieldNames()
    {
        var incident = CreateIncident("incident-json");
        var json = ProtobufJson.Format(incident);
        var parsed = ProtobufJson.Parse(json, IncidentOpened.Parser);

        Assert.Contains("\"incidentId\"", json);
        Assert.Contains("\"SEVERITY_CRITICAL\"", json);
        Assert.Equal(incident.IncidentId, parsed.IncidentId);
        Assert.Equal(incident.Severity, parsed.Severity);
    }

    [Fact]
    public void DemoDataContainsWildcardTeamThreeLevelsAndThirtyDayShift()
    {
        var now = DateTime.UtcNow;

        var demo = DemoDataFactory.Create(now);

        Assert.Equal(3, demo.Users.Count);
        Assert.Contains("*", demo.Team.Services);
        Assert.Equal(new[] { 1, 2, 3 }, demo.Policy.Levels.Select(level => level.Level));
        Assert.Equal("ana", Assert.Single(demo.Schedule.Shifts).UserId);
        Assert.Equal(TimeSpan.FromDays(30), demo.Schedule.Shifts[0].EndsAt - demo.Schedule.Shifts[0].StartsAt);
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

    private static EscalationService CreateEscalationService(
        InMemoryNotificationRepository repository,
        FakeNotificationChannel channel,
        FakeEventPublisher publisher) =>
        new(
            repository,
            new OnCallService(repository),
            channel,
            publisher,
            NullLogger<EscalationService>.Instance);

    private static IncidentOpened CreateIncident(string id) =>
        new()
        {
            EventId = Guid.NewGuid().ToString(),
            OccurredAt = Timestamp.FromDateTime(DateTime.UtcNow),
            IncidentId = id,
            Title = "Checkout is down",
            Service = "checkout-api",
            Severity = Severity.Critical
        };

    private static WebhookNotificationChannel CreateWebhookChannel(
        string type,
        HttpClient client) =>
        new(
            new SingleClientFactory(client),
            Options.Create(new ChannelSettings { Type = type, WebhookUrl = "https://example.test/hook" }),
            NullLogger<WebhookNotificationChannel>.Instance);

    private sealed class FakeNotificationChannel : INotificationChannel
    {
        public string Name => "log";

        public bool Result { get; set; } = true;

        public List<string> Messages { get; } = [];

        public Task<bool> SendAsync(string message, CancellationToken cancellationToken)
        {
            Messages.Add(message);
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeEventPublisher : INotificationEventPublisher
    {
        public List<(string IncidentId, OnCallPerson Recipient, bool Success)> Notifications { get; } = [];

        public List<(string IncidentId, int From, int To, IReadOnlyCollection<OnCallPerson> Recipients)> Escalations { get; } = [];

        public Task PublishNotificationSentAsync(
            string incidentId,
            OnCallPerson recipient,
            string channel,
            bool success,
            CancellationToken cancellationToken)
        {
            Notifications.Add((incidentId, recipient, success));
            return Task.CompletedTask;
        }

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

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class CapturingHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return responseFactory(request);
        }
    }
}
