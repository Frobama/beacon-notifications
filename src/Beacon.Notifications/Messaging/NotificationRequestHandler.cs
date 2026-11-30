using System.Text;
using System.Text.Json;
using Beacon.Notifications.Models;
using Beacon.Notifications.Persistence;
using Beacon.Notifications.Services;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NotificationsContract = Beacon.Notifications.V1;
using StoredEscalationPolicy = Beacon.Notifications.Models.EscalationPolicy;

namespace Beacon.Notifications.Messaging;

public sealed class NotificationRequestHandler(
    INotificationRepository repository,
    OnCallService onCallService,
    EscalationService escalationService,
    ILogger<NotificationRequestHandler> logger)
{
    public Task HandleOnCallAsync(NatsMsg<byte[]> message, CancellationToken cancellationToken) =>
        HandleAsync<NotificationsContract.GetOnCallRequest, NotificationsContract.GetOnCallResponse>(
            message,
            async request =>
            {
                var at = request.At is null
                    ? DateTime.UtcNow
                    : request.At.ToDateTime().ToUniversalTime();
                var people = await onCallService.GetOnCallAsync(request.TeamId, at, cancellationToken);
                var response = new NotificationsContract.GetOnCallResponse();
                response.Users.Add(people.Select(person => new NotificationsContract.OnCallUser
                {
                    UserId = person.UserId,
                    Name = person.Name,
                    Email = person.Email,
                    Level = person.Level
                }));
                return response;
            },
            cancellationToken);

    public Task HandleTeamsAsync(NatsMsg<byte[]> message, CancellationToken cancellationToken) =>
        HandleAsync<NotificationsContract.ListTeamsRequest, NotificationsContract.ListTeamsResponse>(
            message,
            async _ =>
            {
                var teams = await repository.GetTeamsAsync(cancellationToken);
                var response = new NotificationsContract.ListTeamsResponse();
                response.Teams.Add(teams.Select(team => new NotificationsContract.Team
                {
                    Id = team.Id,
                    Name = team.Name,
                    Services = { team.Services }
                }));
                return response;
            },
            cancellationToken);

    public Task HandlePoliciesAsync(NatsMsg<byte[]> message, CancellationToken cancellationToken) =>
        HandleAsync<NotificationsContract.ListPoliciesRequest, NotificationsContract.ListPoliciesResponse>(
            message,
            async request =>
            {
                if (await repository.GetTeamAsync(request.TeamId, cancellationToken) is null)
                {
                    throw new KeyNotFoundException($"Team '{request.TeamId}' was not found.");
                }

                var policies = await repository.GetPoliciesAsync(request.TeamId, cancellationToken);
                var response = new NotificationsContract.ListPoliciesResponse();
                response.Policies.Add(policies.Select(ToContract));
                return response;
            },
            cancellationToken);

    public Task HandleSchedulesAsync(NatsMsg<byte[]> message, CancellationToken cancellationToken) =>
        HandleAsync<NotificationsContract.ListSchedulesRequest, NotificationsContract.ListSchedulesResponse>(
            message,
            async request =>
            {
                if (await repository.GetTeamAsync(request.TeamId, cancellationToken) is null)
                {
                    throw new KeyNotFoundException($"Team '{request.TeamId}' was not found.");
                }

                var schedules = await repository.GetSchedulesAsync(request.TeamId, cancellationToken);
                var response = new NotificationsContract.ListSchedulesResponse();
                response.Schedules.Add(schedules.Select(ToContract));
                return response;
            },
            cancellationToken);

    public Task HandleCreateScheduleAsync(NatsMsg<byte[]> message, CancellationToken cancellationToken) =>
        HandleAsync<NotificationsContract.CreateScheduleRequest, NotificationsContract.CreateScheduleResponse>(
            message,
            async request =>
            {
                if (string.IsNullOrWhiteSpace(request.TeamId))
                {
                    throw new ArgumentException("team_id is required.");
                }

                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    throw new ArgumentException("name is required.");
                }

                if (request.Shifts.Count == 0)
                {
                    throw new ArgumentException("At least one schedule shift is required.");
                }

                if (await repository.GetTeamAsync(request.TeamId, cancellationToken) is null)
                {
                    throw new KeyNotFoundException($"Team '{request.TeamId}' was not found.");
                }

                var shifts = request.Shifts.Select(shift =>
                {
                    if (shift.EndsAt is null || shift.StartsAt is null)
                    {
                        throw new ArgumentException("Each shift must have a start and end time.");
                    }

                    var startsAt = shift.StartsAt.ToDateTime().ToUniversalTime();
                    var endsAt = shift.EndsAt.ToDateTime().ToUniversalTime();
                    if (endsAt <= startsAt)
                    {
                        throw new ArgumentException("Each shift must end after it starts.");
                    }

                    if (string.IsNullOrWhiteSpace(shift.UserId))
                    {
                        throw new ArgumentException("Each shift must have a user_id.");
                    }

                    return new ScheduleShift
                    {
                        UserId = shift.UserId,
                        StartsAt = startsAt,
                        EndsAt = endsAt
                    };
                }).ToList();

                var schedule = new Schedule
                {
                    Id = Guid.NewGuid().ToString(),
                    TeamId = request.TeamId,
                    Name = request.Name.Trim(),
                    Shifts = shifts
                };
                await repository.CreateScheduleAsync(schedule, cancellationToken);
                return new NotificationsContract.CreateScheduleResponse
                {
                    Schedule = ToContract(schedule)
                };
            },
            cancellationToken);

    public async Task HandleForceEscalationAsync(NatsMsg<byte[]> message, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.ReplyTo))
        {
            logger.LogWarning("Ignoring request on {Subject} without a reply subject", message.Subject);
            return;
        }

        try
        {
            var json = message.Data is { Length: > 0 }
                ? Encoding.UTF8.GetString(message.Data)
                : "{}";
            using var document = JsonDocument.Parse(json);
            var incidentId = document.RootElement.TryGetProperty("incidentId", out var property)
                ? property.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(incidentId))
            {
                throw new ArgumentException("incidentId is required.");
            }

            var result = await escalationService.ForceEscalateAsync(incidentId, cancellationToken);
            var response = JsonSerializer.Serialize(new
            {
                previousLevel = result.PreviousLevel,
                currentLevel = result.CurrentLevel,
                status = result.Status.ToString()
            });
            await message.ReplyAsync(
                Encoding.UTF8.GetBytes(response),
                cancellationToken: cancellationToken);
        }
        catch (KeyNotFoundException exception)
        {
            await ReplyErrorAsync(message, "NOT_FOUND", exception.Message, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            await ReplyErrorAsync(message, "INVALID_ARGUMENT", exception.Message, cancellationToken);
        }
        catch (JsonException exception)
        {
            await ReplyErrorAsync(message, "INVALID_ARGUMENT", "Request payload is not valid JSON.", cancellationToken);
            logger.LogWarning(exception, "Invalid JSON request on {Subject}", message.Subject);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Request handler failed for {Subject}", message.Subject);
            await ReplyErrorAsync(message, "INTERNAL", "The request could not be completed.", cancellationToken);
        }
    }

    private async Task HandleAsync<TRequest, TResponse>(
        NatsMsg<byte[]> message,
        Func<TRequest, Task<TResponse>> handler,
        CancellationToken cancellationToken)
        where TRequest : IMessage<TRequest>, new()
        where TResponse : IMessage<TResponse>, new()
    {
        if (string.IsNullOrWhiteSpace(message.ReplyTo))
        {
            logger.LogWarning("Ignoring request on {Subject} without a reply subject", message.Subject);
            return;
        }

        try
        {
            var json = message.Data is { Length: > 0 }
                ? Encoding.UTF8.GetString(message.Data)
                : "{}";
            var request = new TRequest().Descriptor.Parser.ParseJson(json);
            var response = await handler((TRequest)request);
            await message.ReplyAsync(
                Encoding.UTF8.GetBytes(ProtobufJson.Format(response)),
                cancellationToken: cancellationToken);
        }
        catch (KeyNotFoundException exception)
        {
            await ReplyErrorAsync(message, "NOT_FOUND", exception.Message, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            await ReplyErrorAsync(message, "INVALID_ARGUMENT", exception.Message, cancellationToken);
        }
        catch (Exception exception) when (
            exception is InvalidProtocolBufferException or InvalidJsonException)
        {
            await ReplyErrorAsync(message, "INVALID_ARGUMENT", "Request payload is not valid Protobuf JSON.", cancellationToken);
            logger.LogWarning(exception, "Invalid Protobuf JSON request on {Subject}", message.Subject);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Request handler failed for {Subject}", message.Subject);
            await ReplyErrorAsync(message, "INTERNAL", "The request could not be completed.", cancellationToken);
        }
    }

    private async Task ReplyErrorAsync(
        NatsMsg<byte[]> message,
        string code,
        string description,
        CancellationToken cancellationToken)
    {
        var headers = new NatsHeaders
        {
            ["Beacon-Error-Code"] = code,
            ["Beacon-Error-Message"] = description
        };
        await message.ReplyAsync(
            Array.Empty<byte>(),
            headers: headers,
            cancellationToken: cancellationToken);
    }

    private static NotificationsContract.EscalationPolicy ToContract(StoredEscalationPolicy policy)
    {
        var result = new NotificationsContract.EscalationPolicy
        {
            Id = policy.Id,
            TeamId = policy.TeamId,
            Name = policy.Name
        };
        result.Levels.Add(policy.Levels.Select(level => new NotificationsContract.EscalationLevel
        {
            Level = level.Level,
            WaitMinutes = level.WaitMinutes,
            UserIds = { level.UserIds }
        }));
        return result;
    }

    private static NotificationsContract.Schedule ToContract(Schedule schedule)
    {
        var result = new NotificationsContract.Schedule
        {
            Id = schedule.Id,
            TeamId = schedule.TeamId,
            Name = schedule.Name
        };
        result.Shifts.Add(schedule.Shifts.Select(shift => new NotificationsContract.ScheduleShift
        {
            UserId = shift.UserId,
            StartsAt = Timestamp.FromDateTime(DateTime.SpecifyKind(shift.StartsAt, DateTimeKind.Utc)),
            EndsAt = Timestamp.FromDateTime(DateTime.SpecifyKind(shift.EndsAt, DateTimeKind.Utc))
        }));
        return result;
    }
}
