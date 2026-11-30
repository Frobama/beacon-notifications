using Beacon.Common.V1;
using Beacon.Notifications.Models;

namespace Beacon.Notifications.Services;

public static class NotificationMessageFormatter
{
    public static string FormatIncident(
        string incidentId,
        string title,
        string service,
        Severity severity,
        int level,
        IReadOnlyCollection<OnCallPerson> recipients)
    {
        var people = recipients.Count == 0
            ? "sin persona de guardia"
            : string.Join(", ", recipients.Select(person => person.Name));
        var severityName = severity.ToString().Replace("Severity", "", StringComparison.Ordinal).ToUpperInvariant();
        return $"[{severityName}] " +
               $"{service}: {title} | incidente {incidentId} | nivel {level} | avisados: {people}";
    }

    public static string FormatStatus(string incidentId, string status) =>
        $"Incidente {incidentId}: {status}; el escalamiento se detuvo.";
}
