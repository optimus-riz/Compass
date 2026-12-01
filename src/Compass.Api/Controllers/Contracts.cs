using Compass.Api.Storage;

namespace Compass.Api.Controllers;

public sealed record OutboundView(
    string Id, string Kind, string Status, string SenderId, string ReceiverId, string DocumentTypeId, string? DocumentNumber,
    int Attempts, DateTimeOffset CreatedAt, DateTimeOffset? NextAttemptAt, DateTimeOffset? SentAt, string? LastError,
    string? As4MessageId, string? ReceiverEndpointUrl, string? ReceiverAccessPoint, string? InReplyTo, object Links)
{
    public static OutboundView From(OutboundMessage m) => new(
        m.Id, m.Kind, m.Status.ToString(), m.SenderId, m.ReceiverId, m.DocumentTypeId, m.DocumentNumber, m.Attempts, m.CreatedAt,
        m.Status is OutboundStatus.Queued or OutboundStatus.Retrying ? m.NextAttemptAt : null, m.SentAt, m.LastError, m.As4MessageId,
        m.ReceiverEndpointUrl, m.ReceiverAccessPoint, m.InReplyTo,
        new { self = $"/api/v1/outbound/{m.Id}", ubl = $"/api/v1/outbound/{m.Id}/ubl", xhe = $"/api/v1/outbound/{m.Id}/xhe" });
}

public sealed record InboundView(
    string Id, string Kind, string Status, string SenderId, string ReceiverId, string? DocumentTypeId, string? DocumentNumber,
    DateOnly? DocumentIssueDate, string XheHeaderId, string? As4MessageId, string? SendingAccessPoint, DateTimeOffset ReceivedAt,
    DateTimeOffset? DeliveredAt, DateTimeOffset? AcknowledgedAt, string? Error, string? RelatedOutboundId, object Links)
{
    public static InboundView From(InboundMessage m) => new(
        m.Id, m.Kind, m.Status.ToString(), m.SenderId, m.ReceiverId, m.DocumentTypeId, m.DocumentNumber, m.DocumentIssueDate,
        m.XheHeaderId, m.As4MessageId, m.SendingAccessPoint, m.ReceivedAt, m.DeliveredAt, m.AcknowledgedAt, m.Error, m.RelatedOutboundId,
        new
        {
            self = $"/api/v1/inbox/{m.Id}", invoice = m.Kind == "invoice" ? $"/api/v1/inbox/{m.Id}/invoice" : null,
            ubl = $"/api/v1/inbox/{m.Id}/ubl", xhe = $"/api/v1/inbox/{m.Id}/xhe", acknowledge = $"/api/v1/inbox/{m.Id}/ack"
        });
}

public sealed record CustomerView(
    string Id, string Name, string ParticipantId, string? ContactEmail, string ApiKeyPrefix, string? WebhookUrl,
    bool? AutoReceiptAcknowledgement, bool Active, DateTimeOffset CreatedAt, RegistrationState Registration, string? PartnerId)
{
    public static CustomerView From(Customer c) => new(c.Id, c.Name, c.ParticipantId, c.ContactEmail, c.ApiKeyPrefix, c.WebhookUrl,
        c.AutoReceiptAcknowledgement, c.Active, c.CreatedAt, c.Registration, c.PartnerId);
}

public sealed record PartnerView(string Id, string Name, string? ContactEmail, string ApiKeyPrefix, bool Active, DateTimeOffset CreatedAt,
    string? WebhookUrl)
{
    public static PartnerView From(Partner p) => new(p.Id, p.Name, p.ContactEmail, p.ApiKeyPrefix, p.Active, p.CreatedAt, p.WebhookUrl);
}

/// <summary>Returned once when a partner is created or its key is rotated.</summary>
public sealed record PartnerCredentials(PartnerView Partner, string PartnerKey);

public sealed class CreatePartnerRequest
{
    /// <summary>The application's name, e.g. "Optimus".</summary>
    public string Name { get; set; } = "";
    public string? ContactEmail { get; set; }
}

public sealed class UpdatePartnerRequest
{
    public string? Name { get; set; }
    public string? ContactEmail { get; set; }

    /// <summary>false disables the partner key (its customers' own keys keep working).</summary>
    public bool? Active { get; set; }
}

/// <summary>One call to the DBNAlliance registration API (SML or SMP) and its answer.</summary>
public sealed record RegistrationStep(string Step, bool Success, int StatusCode, string Body);

/// <summary>An audit log entry; details is the stored JSON as an object.</summary>
public sealed record AuditView(
    long Id, DateTimeOffset At, string ActorType, string ActorId, string Action, string TargetType, string TargetId,
    System.Text.Json.JsonElement? Details, string? IpAddress)
{
    public static AuditView From(AuditEntry a) => new(a.Id, a.At, a.ActorType, a.ActorId, a.Action, a.TargetType, a.TargetId,
        a.Details is null ? null : System.Text.Json.JsonDocument.Parse(a.Details).RootElement, a.IpAddress);
}

/// <summary>Returned once when a customer is created or its key is rotated.</summary>
public sealed record CustomerCredentials(CustomerView Customer, string ApiKey, string WebhookSecret);

public sealed class CreateCustomerRequest
{
    /// <summary>Company name.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The customer's DBNAlliance Participant ID, "{scheme}::{value}", e.g. "US:EIN::123456789" or
    /// "DUNS::028916588". The scheme must be in the DBNAlliance list (Policy for Using Identifiers, Appendix A).
    /// </summary>
    public string ParticipantId { get; set; } = "";

    public string? ContactEmail { get; set; }
    public string? WebhookUrl { get; set; }
    public bool? AutoReceiptAcknowledgement { get; set; }

    /// <summary>Also register the customer in the SML/SMP right away (needs the registration settings).</summary>
    public bool RegisterOnNetwork { get; set; }
}

public sealed class UpdateCustomerRequest
{
    public string? Name { get; set; }
    public string? ContactEmail { get; set; }
    public string? WebhookUrl { get; set; }
    public bool? AutoReceiptAcknowledgement { get; set; }
    public bool? Active { get; set; }
}

public sealed class WebhookConfigRequest
{
    /// <summary>HTTPS URL that receives events. Empty to disable webhooks (use the inbox API instead).</summary>
    public string? Url { get; set; }

    /// <summary>Generate a new signing secret.</summary>
    public bool RotateSecret { get; set; }
}

public sealed class AcknowledgeRequest
{
    /// <summary>Send a DBNAlliance Receipt Acknowledgement to the sender (default true).</summary>
    public bool SendReceiptAcknowledgement { get; set; } = true;

    public string? Note { get; set; }
}
