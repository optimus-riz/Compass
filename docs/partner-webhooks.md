# Partner webhooks: what the partner app receives

This page is for the developers of a **partner app** (for example Optimus). It explains how Compass
tells the app that something happened to one of its customers, and shows the exact requests the app
receives.

## In short

- The partner app has **one** HTTPS endpoint, for example `POST https://app.optimus.example/compass/events`.
- Compass POSTs **every event of every customer of the partner** to that endpoint: invoices received by
  its buyers, and the delivery status of invoices sent by its merchants.
- Each event says **which customer** it is about (`customer.id` and `customer.participantId`).
- Each request is **signed** with the partner's webhook secret, so the app can check that it really
  comes from Compass.
- The partner's customers have no webhook of their own. Compass refuses a `webhookUrl` for them with
  400, or 409 when the customer itself calls `PUT /api/v1/me/webhook`.
- Notifying people (in-app, email, SMS, push) is the partner app's job. Compass tells the app; the
  app tells its users.

```
Merchant clicks "Send" in the partner app
  → partner app → Compass (merchant's API key) → DBNAlliance network → Compass inbox of the buyer
  → Compass POSTs "invoice.received, customer = the buyer" to the partner webhook
  → partner app reads the invoice (buyer's API key), shows it and notifies the buyer
  → Compass POSTs "document.sent, customer = the merchant" → partner app tells the merchant "delivered"
```

## Setting it up (once)

The full reference of the partner and customer API, with a *Test Request* button, is on the Compass
server at `/scalar`.

All calls use the partner key (`X-Partner-Key`).

| Method | Path | Purpose |
|---|---|---|
| PUT | `/api/v1/partner/webhook` | Set the URL. Returns the signing secret. `{"url": "", ...}` turns the webhook off. `"rotateSecret": true` issues a new secret. |
| POST | `/api/v1/partner/webhook/test` | Sends a `webhook.test` event to the URL. |
| GET | `/api/v1/partner/webhook/deliveries[?limit=50]` | The last deliveries: event, customer, status, attempts, last HTTP status and error, and the payload. |
| GET | `/api/v1/partner` | Shows the current `webhookUrl` (never the secret). |

```http
PUT /api/v1/partner/webhook
X-Partner-Key: cpk_test_…
Content-Type: application/json

{ "url": "https://app.optimus.example/compass/events" }
```

```json
{ "webhookUrl": "https://app.optimus.example/compass/events", "webhookSecret": "whsec_…" }
```

Keep the secret on the server, next to the partner key. Call the same request again with
`"rotateSecret": true` to replace it. Events sent after that are signed with the new secret only.

## What every request looks like

```http
POST /compass/events HTTP/1.1
Host: app.optimus.example
Content-Type: application/json; charset=utf-8
User-Agent: Compass-Webhooks/1.0
X-Compass-Event: invoice.received
X-Compass-Delivery: evt_c9ykhz0nrhfouvkt1zic
X-Compass-Signature: t=1795436754,v1=2f35dd6918e5bfa5fa6ef33dbe7e3b6be5edd94681d30f98f3cc55a1cd34f98d

{ "id": "evt_c9ykhz0nrhfouvkt1zic", "type": "invoice.received", ... }
```

| Header | Meaning |
|---|---|
| `X-Compass-Event` | The event type (same as `type` in the body). |
| `X-Compass-Delivery` | The event ID (same as `id` in the body). A retry carries the **same** ID, so use it to ignore duplicates. |
| `X-Compass-Signature` | `t=<unix seconds>,v1=<hex HMAC-SHA256(secret, "<t>.<raw body>")>`. |

The body always has this shape:

| Field | Meaning |
|---|---|
| `id` | Event ID (`evt_…`). |
| `type` | Event type, see below. |
| `createdAt` | When the event happened (UTC). |
| `environment` | `pilot` (DBNAlliance test network) or `production`. |
| `customer` | **Which of your customers the event is about:** `id` (`cus_…`, as returned when you created the customer) and `participantId`. Not present on `webhook.test`. |
| `data` | The event details, depending on `type`. |

## The events

| Event | About which customer | What happened | Typical notification |
|---|---|---|---|
| `invoice.received` | the **buyer** | An invoice arrived in the buyer's inbox. | Buyer: "You received invoice INV-123 from X, $176.50." |
| `document.received` | the **buyer** | Another document arrived, for example a credit note. | Buyer: "You received a credit note." |
| `document.sent` | the **merchant** | The merchant's invoice was delivered to the buyer's Access Point. | Merchant: "Invoice INV-123 was delivered." |
| `document.failed` | the **merchant** | The invoice could not be delivered (after retries, or a permanent error). | Merchant: "Invoice INV-123 could not be sent: <reason>." |
| `document.acknowledged` | the **merchant** | The buyer confirmed receipt (Receipt Acknowledgement). | Merchant: "The buyer received invoice INV-123." |
| `document.rejected` | the **merchant** | The buyer's Access Point rejected the invoice (Message Level Response). | Merchant: "Invoice INV-123 was rejected: <reason>." |
| `webhook.test` | none | You called `POST /api/v1/partner/webhook/test`. | None. |

The examples below were captured from a real run on a local Compass. Only the long invoice and UBL
parts are shortened.

### `invoice.received` (to notify the buyer)

```json
{
  "id": "evt_c9ykhz0nrhfouvkt1zic",
  "type": "invoice.received",
  "createdAt": "2026-11-23T12:25:52.7561675+00:00",
  "environment": "pilot",
  "customer": {
    "id": "cus_sn5p8e5iy2k5j1ccsj7h",
    "participantId": "GLN::9743675100033"
  },
  "data": {
    "inboundId": "in_allukaqvkmyc67miwxgc",
    "kind": "invoice",
    "senderId": "US:EIN::734367511",
    "receiverId": "GLN::9743675100033",
    "documentTypeId": "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##DBNAlliance-1.0-data-Core",
    "documentNumber": "INV-2026-0001",
    "xheHeaderId": "out_pi7je848hwn3p7c8pgxy",
    "as4MessageId": "3a0824e3-68f4-42e5-8eba-3608e8cabefd@loopback.compass",
    "receivedAt": "2026-11-23T12:25:52.749416+00:00",
    "invoice": {
      "invoiceNumber": "INV-2026-0001",
      "issueDate": "2026-11-02",
      "dueDate": "2026-12-02",
      "currency": "USD",
      "note": "Thank you for your business",
      "purchaseOrderNumber": "PO-4300022",
      "seller": {
        "identifier": "US:EIN::734367511",
        "name": "Gadgets R Us, Inc.",
        "address": { "lines": ["24 Willie Mays Plz"], "city": "San Francisco", "postalCode": "94107", "state": "CA", "country": "US" },
        "contact": { "name": "Accounts Receivable", "email": "ar@gadgets.example" }
      },
      "buyer": {
        "identifier": "GLN::9743675100033",
        "name": "ACME Corp.",
        "address": { "lines": ["1100 E 9th St."], "city": "Cleveland", "postalCode": "44114", "state": "OH", "country": "US" },
        "contact": { "name": "E. Presley" }
      },
      "payment": { "meansCode": "31", "paymentId": "INV-2026-0001", "terms": "Net 30", "...": "…" },
      "lines": [
        { "id": "1", "quantity": 1, "unitCode": "EA", "unitPrice": 200.0, "itemName": "Giant ballpoint pen", "lineAmount": 150.0, "...": "…" },
        { "id": "2", "quantity": 100, "unitCode": "EA", "unitPrice": 1.0, "itemName": "Jumbo paper sheets", "lineAmount": 100.0 }
      ],
      "totals": {
        "lineExtensionAmount": 250.0,
        "allowanceTotalAmount": 100.0,
        "chargeTotalAmount": 1.0,
        "taxExclusiveAmount": 151.0,
        "taxAmount": 25.5,
        "taxInclusiveAmount": 176.5,
        "prepaidAmount": 0,
        "payableAmount": 176.5
      }
    },
    "ublBase64": "PD94bWwgdmVyc2lvbj0iMS4wIiBlbmNvZGluZz0idXRmLTgiPz48SW52b2lj…",
    "links": {
      "self": "/api/v1/inbox/in_allukaqvkmyc67miwxgc",
      "ubl": "/api/v1/inbox/in_allukaqvkmyc67miwxgc/ubl",
      "xhe": "/api/v1/inbox/in_allukaqvkmyc67miwxgc/xhe",
      "acknowledge": "/api/v1/inbox/in_allukaqvkmyc67miwxgc/ack"
    }
  }
}
```

- `data.invoice` has the same JSON shape as for sending, so the app can show the invoice straight
  from the event: seller, buyer, lines, `totals.payableAmount`, `dueDate`.
- When the invoice has attachments (for example a PDF copy), `links.attachments` is present.
  Download the files with the **buyer's** API key: `GET /api/v1/inbox/{inboundId}/attachments`.
- `ublBase64` is the official UBL XML. It is left out when it is over 1 MB; use `links.ubl` then.
- To confirm receipt to the merchant, call `POST /api/v1/inbox/{inboundId}/ack` with the buyer's key.
  The merchant then gets `document.acknowledged`.

`document.received` has the same shape, with `kind` such as `credit-note` or `document`. Its
`invoice` is not present when the document is not an invoice.

### `document.sent` (to notify the merchant)

```json
{
  "id": "evt_55l9iec2t91quwj381yt",
  "type": "document.sent",
  "createdAt": "2026-11-23T12:25:52.765083+00:00",
  "environment": "pilot",
  "customer": {
    "id": "cus_8jx2xb5our0wu37585eg",
    "participantId": "US:EIN::734367511"
  },
  "data": {
    "outboundId": "out_pi7je848hwn3p7c8pgxy",
    "kind": "invoice",
    "status": "sent",
    "documentNumber": "INV-2026-0001",
    "receiverId": "GLN::9743675100033",
    "documentTypeId": "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##DBNAlliance-1.0-data-Core",
    "attempts": 1,
    "as4MessageId": "3a0824e3-68f4-42e5-8eba-3608e8cabefd@loopback.compass",
    "receiverEndpointUrl": "loopback://compass",
    "sentAt": "2026-11-23T12:25:52.7602967+00:00"
  }
}
```

`data.outboundId` is the `id` that `POST /api/v1/invoices` returned when the merchant sent the
invoice, so the app can find its own record.

### `document.failed` (to notify the merchant)

Same shape as `document.sent`, with `status: "failed"` and the reason in `error`:

```json
{
  "id": "evt_…",
  "type": "document.failed",
  "createdAt": "2026-11-23T12:40:10.112Z",
  "environment": "pilot",
  "customer": { "id": "cus_8jx2xb5our0wu37585eg", "participantId": "US:EIN::734367511" },
  "data": {
    "outboundId": "out_…",
    "kind": "invoice",
    "status": "failed",
    "documentNumber": "INV-2026-0002",
    "receiverId": "GLN::9743675100033",
    "documentTypeId": "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##DBNAlliance-1.0-data-Core",
    "attempts": 3,
    "error": "Receiver GLN::9743675100033 is not registered on the DBNAlliance network."
  }
}
```

### `document.acknowledged` (to notify the merchant)

```json
{
  "id": "evt_84gdw7gv0knwe7iefkx0",
  "type": "document.acknowledged",
  "createdAt": "2026-11-23T12:25:54.8639786+00:00",
  "environment": "pilot",
  "customer": {
    "id": "cus_8jx2xb5our0wu37585eg",
    "participantId": "US:EIN::734367511"
  },
  "data": {
    "outboundId": "out_pi7je848hwn3p7c8pgxy",
    "documentNumber": "INV-2026-0001",
    "receiverId": "GLN::9743675100033",
    "responseInboundId": "in_16zip4gm61xniglcut0l",
    "responses": [
      { "responseCode": "RECEIVED" }
    ]
  }
}
```

### `document.rejected` (to notify the merchant)

Same shape as `document.acknowledged`. `responses` says why:

```json
{
  "id": "evt_…",
  "type": "document.rejected",
  "createdAt": "2026-11-23T12:45:02.401Z",
  "environment": "pilot",
  "customer": { "id": "cus_8jx2xb5our0wu37585eg", "participantId": "US:EIN::734367511" },
  "data": {
    "outboundId": "out_…",
    "documentNumber": "INV-2026-0003",
    "receiverId": "GLN::9743675100033",
    "responseInboundId": "in_…",
    "responses": [
      { "responseCode": "RE", "description": "Schematron validation failed: BR-CO-15 …", "statusReasonCode": "BV" }
    ]
  }
}
```

### `webhook.test`

```json
{
  "id": "evt_3hcy6l491w6wy2y3nwte",
  "type": "webhook.test",
  "createdAt": "2026-11-23T12:25:51.3906719+00:00",
  "environment": "pilot",
  "data": { "message": "Hello from Compass" }
}
```

## What the partner app has to do

1. **Expose one public HTTPS endpoint** that accepts `POST` with a JSON body.
2. **Check the signature** on every request (code below). Reject the request with 401 if it fails.
3. **Answer 2xx quickly**, within a few seconds. Save the event, answer, and do the slow work
   (fetching attachments, sending emails) in the background. Without a 2xx in time, Compass retries
   for about 11 hours.
4. **Ignore duplicates.** Keep the `X-Compass-Delivery` IDs you processed. A retry has the same ID.
5. **Map `customer.id` to your own user or company.** Save the `cus_…` ID when you create the customer
   in Compass.
6. **Notify the person** in your own way: in-app, email, SMS or push.
7. To read more about a received invoice, use the **buyer's** API key (`X-Api-Key`) with
   `GET /api/v1/inbox/{inboundId}/invoice` or `/attachments`.

### Sample receiver (ASP.NET Core minimal API)

```csharp
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var app = WebApplication.CreateBuilder(args).Build();
var secret = app.Configuration["Compass:WebhookSecret"]!;   // the whsec_… from PUT /api/v1/partner/webhook

app.MapPost("/compass/events", async (HttpRequest request, ILogger<Program> log) =>
{
    using var reader = new StreamReader(request.Body);
    var body = await reader.ReadToEndAsync();               // the raw body, exactly as received

    if (!Verify(secret, request.Headers["X-Compass-Signature"].ToString(), body))
        return Results.Unauthorized();

    var deliveryId = request.Headers["X-Compass-Delivery"].ToString();
    // if (AlreadyProcessed(deliveryId)) return Results.Ok();   // retries carry the same ID

    using var doc = JsonDocument.Parse(body);
    var evt = doc.RootElement;
    var type = evt.GetProperty("type").GetString();
    var customerId = evt.TryGetProperty("customer", out var c) ? c.GetProperty("id").GetString() : null;

    switch (type)
    {
        case "invoice.received":
            var data = evt.GetProperty("data");
            var number = data.GetProperty("documentNumber").GetString();
            var seller = data.GetProperty("invoice").GetProperty("seller").GetProperty("name").GetString();
            var amount = data.GetProperty("invoice").GetProperty("totals").GetProperty("payableAmount").GetDecimal();
            // Queue: notify the user who owns customerId: "Invoice {number} from {seller}: {amount}"
            log.LogInformation("Invoice {Number} from {Seller} for {Customer}", number, seller, customerId);
            break;
        case "document.sent":
        case "document.failed":
        case "document.acknowledged":
        case "document.rejected":
            // Queue: update the merchant's invoice (data.outboundId) and notify the merchant.
            log.LogInformation("{Type} for {Customer}", type, customerId);
            break;
    }
    return Results.Ok();                                      // answer fast; do slow work in the background
});

app.Run();

static bool Verify(string secret, string header, string body)
{
    try
    {
        var parts = header.Split(',').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var t = long.Parse(parts["t"]);
        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - t) > 300) return false;   // too old: possible replay
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}"));
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(parts["v1"]), mac);
    }
    catch (Exception e) when (e is FormatException or KeyNotFoundException or IndexOutOfRangeException)
    {
        return false;
    }
}
```

## Good to know

- **No webhook URL set:** nothing is sent. The events are not stored for later, but invoices are still
  delivered and stay readable through each customer's inbox API (`GET /api/v1/inbox`).
- **Disabled partner:** the partner key stops working, but the webhook keeps receiving its customers'
  events, because their invoices keep flowing.
- **Another partner** never receives events about your customers.
- **Retries:** an event that does not get a 2xx answer is tried again on a schedule, for about 11
  hours. Then it is marked `Failed` in `GET /api/v1/partner/webhook/deliveries`.
- **Order:** events usually arrive in order but this is not guaranteed. For example, `document.acknowledged`
  can in rare cases arrive before `document.sent`. Use `createdAt` when order matters.
