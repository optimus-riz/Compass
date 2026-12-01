using System.Security.Cryptography;

namespace Compass.Api.Storage;

/// <summary>
/// A customer of your Access Point: a business that sends and/or receives documents through Compass.
/// In DBNAlliance terms this is a Participant (Corner 1 when sending, Corner 4 when receiving), identified
/// on the network by its Participant Identifier (e.g. "US:EIN::123456789").
/// </summary>
public sealed class Customer
{
    public string Id { get; set; } = Ids.New("cus");
    public string Name { get; set; } = "";

    /// <summary>DBNAlliance Participant Identifier in "{scheme}::{value}" form.</summary>
    public string ParticipantId { get; set; } = "";

    public string? ContactEmail { get; set; }

    /// <summary>The partner (application) that manages this customer; null when the admin manages it directly.</summary>
    public string? PartnerId { get; set; }

    /// <summary>SHA-256 of the customer's API key (the key itself is shown once at creation).</summary>
    public string ApiKeyHash { get; set; } = "";
    public string ApiKeyPrefix { get; set; } = "";

    /// <summary>Where invoice.received and status events are POSTed. Not used for a partner's customers: their events go to the partner's webhook.</summary>
    public string? WebhookUrl { get; set; }
    public string WebhookSecret { get; set; } = Ids.Secret("whsec");

    /// <summary>Overrides Compass:Inbound:AutoReceiptAcknowledgement for this customer.</summary>
    public bool? AutoReceiptAcknowledgement { get; set; }

    public bool Active { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public RegistrationState Registration { get; set; } = new();
}

/// <summary>
/// An application that uses Compass for its own customers (for example a billing platform and its merchants).
/// With its partner key it creates and manages its customers; it cannot send or receive invoices itself.
/// Each of its customers gets its own API key for that.
/// </summary>
public sealed class Partner
{
    public string Id { get; set; } = Ids.New("ptn");
    public string Name { get; set; } = "";
    public string? ContactEmail { get; set; }

    /// <summary>SHA-256 of the partner key (the key itself is shown once, at creation or rotation).</summary>
    public string ApiKeyHash { get; set; } = "";
    public string ApiKeyPrefix { get; set; } = "";

    /// <summary>
    /// Where Compass POSTs the events of all this partner's customers (invoice.received, document.sent, ...).
    /// Each event says which customer it is about. Customers of a partner have no webhook of their own.
    /// </summary>
    public string? WebhookUrl { get; set; }
    public string WebhookSecret { get; set; } = Ids.Secret("whsec");

    /// <summary>A disabled partner's key stops working. Its customers' own API keys and its webhook keep working.</summary>
    public bool Active { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RegistrationState
{
    public bool SmlRegistered { get; set; }
    public List<string> SmpDocumentTypes { get; set; } = [];
    public DateTimeOffset? LastAttemptAt { get; set; }
    public string? LastError { get; set; }
}

public enum OutboundStatus { Queued, Sending, Retrying, Sent, Failed }

public sealed class OutboundMessage
{
    public string Id { get; set; } = Ids.New("out");
    public string CustomerId { get; set; } = "";

    /// <summary>"invoice", "document", "receipt-acknowledgement" or "message-level-response".</summary>
    public string Kind { get; set; } = "invoice";

    public string SenderId { get; set; } = "";
    public string ReceiverId { get; set; } = "";
    public string DocumentTypeId { get; set; } = "";
    public string ProcessId { get; set; } = "";
    public string? DocumentNumber { get; set; }
    public string XheHeaderId { get; set; } = "";
    public string? IdempotencyKey { get; set; }

    /// <summary>Longest Idempotency-Key header accepted (the key is stored and indexed).</summary>
    public const int MaxIdempotencyKeyLength = 200;

    public OutboundStatus Status { get; set; } = OutboundStatus.Queued;
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset NextAttemptAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SentAt { get; set; }
    public string? LastError { get; set; }

    public string? ReceiverEndpointUrl { get; set; }
    public string? ReceiverAccessPoint { get; set; }
    public string? As4MessageId { get; set; }

    /// <summary>Raw report returned by the AS4 gateway for the last attempt.</summary>
    public string? TransportReport { get; set; }

    /// <summary>Inbound message this one responds to (receipt acknowledgements / MLRs).</summary>
    public string? InReplyTo { get; set; }
}

public enum InboundStatus { Received, Delivered, Acknowledged, Rejected }

public sealed class InboundMessage
{
    public string Id { get; set; } = Ids.New("in");
    public string? CustomerId { get; set; }
    public string SenderId { get; set; } = "";
    public string ReceiverId { get; set; } = "";
    public string? DocumentTypeId { get; set; }
    public string? ProcessId { get; set; }
    public string? DocumentNumber { get; set; }
    public DateOnly? DocumentIssueDate { get; set; }
    public string XheHeaderId { get; set; } = "";
    public string? As4MessageId { get; set; }

    /// <summary>Business identifier of the sending Access Point (Corner 2), when the gateway provides it.</summary>
    public string? SendingAccessPoint { get; set; }

    /// <summary>"invoice", "credit-note", "receipt-acknowledgement", "message-level-response" or "document".</summary>
    public string Kind { get; set; } = "document";

    public InboundStatus Status { get; set; } = InboundStatus.Received;
    public string? Error { get; set; }
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeliveredAt { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }

    /// <summary>For responses: the outbound message they refer to.</summary>
    public string? RelatedOutboundId { get; set; }
}

public enum WebhookStatus { Pending, Delivered, Failed }

public sealed class WebhookDelivery
{
    public string Id { get; set; } = Ids.New("evt");

    /// <summary>The customer the event is about; null only for a partner's webhook.test event.</summary>
    public string? CustomerId { get; set; }

    /// <summary>Set when the event goes to a partner's webhook instead of the customer's own.</summary>
    public string? PartnerId { get; set; }

    public string EventType { get; set; } = "";
    public string Payload { get; set; } = "";
    public string? RelatedId { get; set; }
    public WebhookStatus Status { get; set; } = WebhookStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset NextAttemptAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeliveredAt { get; set; }
    public int? LastStatusCode { get; set; }
    public string? LastError { get; set; }
}

public static class Ids
{
    private const string Alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";

    public static string New(string prefix) => $"{prefix}_{Random(20)}";

    public static string Secret(string prefix) => $"{prefix}_{Random(40)}";

    private static string Random(int length) => RandomNumberGenerator.GetString(Alphabet, length);
}
