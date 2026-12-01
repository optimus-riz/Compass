# Compass

A REST API (C#/.NET 8) for sending and receiving e-invoices over the **DBNAlliance** network
([published documents](https://github.com/dbnalliance/published-documents)).

- **Send:** POST a simple JSON invoice. Compass checks it, computes the totals and turns it into a
  DBNAlliance Core Invoice (UBL 2.3). It wraps the invoice in an XHE envelope, finds the receiver on
  the network (SML → SMP) and delivers it over AS4.
- **Receive:** documents from the network arrive at Compass's network webhook. Compass works out
  which of your customers each document is for and converts invoices back to the same JSON. It then
  pushes them to that customer's own webhook, with a signature. A pull inbox is also available.

**API docs (live):** https://openinvoice.optimusways.com/scalar (DBNAlliance Test network)

---

## 1. How DBNAlliance works (and what it needs from you)

DBNAlliance uses a **four-corner model**:

```mermaid
flowchart LR
  C1["Corner 1<br/>Seller (your customer)"] -->|"JSON → POST /api/v1/invoices"| C2
  subgraph YOU["Your Access Point"]
    C2["Compass + AS4 gateway<br/>(Corner 2 when sending,<br/>Corner 3 when receiving)"]
  end
  C2 -->|"AS4 (signed + encrypted)<br/>XHE envelope + UBL invoice"| C3["Corner 3<br/>Receiver's Access Point"]
  C3 --> C4["Corner 4<br/>Buyer"]
  C2 -. "1. DNS NAPTR lookup" .-> SML[("SML<br/>sml.dbnalliance.net")]
  C2 -. "2. signed endpoint + cert" .-> SMP[("Receiver's SMP")]
```

You asked whether DBNAlliance needs customer IDs. It does. These are the identifiers involved, and
how Compass handles each one:

| Requirement (spec) | What it means for you | Where it lives in Compass |
|---|---|---|
| **Participant Identifier** (Policy for Using Identifiers) | Every company that sends or receives has an identifier of the form `{scheme}::{value}`, for example `US:EIN::123456789`, `DUNS::028916588` or `GLN::1234567890123`. The scheme must be one of the 204 in Appendix A. | Each **customer** has one `participantId`. It is checked and normalized (dashes removed). A customer can only send under its own ID. |
| **Access Point accreditation and certificate** | You (the operator) must be accredited by DBNAlliance as an Access Point. You get an X.509 certificate for AS4 and for the registration API (see *Generating a CSR with OpenSSL*). | Used by the AS4 gateway (`gateway/phase4`) and by the registration client. |
| **Service Provider Identifier** | Your company's own business identifier as an Access Point. | `Compass:AccessPoint:ServiceProviderId`, used in Message Level Responses. |
| **SML + SMP registration** | A customer can only **receive** once it is registered in the SML (DNS) and its accepted document types are published in an SMP. | `POST /api/v1/admin/customers/{id}/register` calls the DBNAlliance mTLS registration API. |
| **AS4 transport** (Profile for AS4) | Messages between Access Points use OASIS BDXR AS4: SOAP 1.2, RSA-SHA256 signatures, AES-256-GCM encryption, signed receipts, retries for up to 12 hours, and duplicate detection. | Delegated to a **phase4** gateway. phase4 is an open-source AS4 implementation with a DBNAlliance profile. |
| **XHE envelope** | Each document travels inside an OASIS XHE envelope (`dbnalliance-envelope-1.0`). | Built and parsed by Compass (`Xhe/`). |
| **Core Invoice** (UBL 2.3) | The invoice format: `CustomizationID = …Invoice-2::Invoice##DBNAlliance-1.0-data-Core`, `ProfileID = bdx:noprocess`. | `Ubl/UblInvoiceWriter.cs` and `UblInvoiceReader.cs`. |
| **Message Level Response / Receipt Acknowledgement** | An MLR rejects a message (Access Point to Access Point, within 24 hours). A Receipt Acknowledgement tells the sender a document was RECEIVED (buyer to seller). | Generated and sent automatically, and also turned into webhook events. |
| **Environments** | Pilot `sml.dbnalliancepilot.net`, Test `sml.dbnalliance.com`, Production `sml.dbnalliance.net`. | `Compass:Environment`. |

So **customers** (the companies you send and receive for) are the main concept in Compass. Each
one has a DBNAlliance Participant ID, an API key and a webhook URL.

---

## 2. Quick start (on your own computer, no network needed)

In **Loopback** mode, documents addressed to customers of the same Compass instance are delivered
internally. This lets you try the full send → receive → webhook → acknowledgement flow without
certificates or an AS4 gateway.

```bash
dotnet run --project src/Compass.Api              # http://localhost:5080 (Development settings)
./scripts/smoke-test.sh                           # end-to-end check (needs curl + jq)
dotnet run --project tests/Compass.SelfTests      # spec and storage checks (SML hashing, UBL, XHE, SMP signatures …)
```

> **Storage in Development.** `appsettings.Development.json` uses SQL Server on the local default
> instance with Windows login (`Server=.;Database=CompassDev`). Compass creates the database and its
> tables on the first start. Without SQL Server, run with `Compass__Storage__Provider=Json` to keep
> everything in JSON files under `data/`. To include the SQL Server checks in the self tests, set
> `COMPASS_TEST_SQL` to a connection string without a database, for example
> `Server=.;Trusted_Connection=True;TrustServerCertificate=True` (the tests create and drop their own database).

> **API reference:** when running on your own computer, open `http://localhost:5080/scalar`; the live
> server's is at https://openinvoice.optimusways.com/scalar (see *API reference page* in section 3). It comes
> from Swashbuckle and Scalar. To build without them, add `-p:CompassOpenApi=false`.
> `Microsoft.Bcl.Cryptography` is always required, so restoring packages needs NuGet access either way.

Step by step:

```bash
# 1. Onboard two customers (admin key comes from appsettings.Development.json)
curl -X POST localhost:5080/api/v1/admin/customers -H "X-Admin-Key: dev-admin-key-change-me" \
  -H "Content-Type: application/json" \
  -d '{"name":"Gadgets R Us","participantId":"US:EIN::224466889","webhookUrl":"http://localhost:5080/dev/webhook-sink"}'
#  → { "customer": {...}, "apiKey": "cmp_test_…", "webhookSecret": "whsec_…" }   (shown once)

curl -X POST localhost:5080/api/v1/admin/customers -H "X-Admin-Key: dev-admin-key-change-me" \
  -H "Content-Type: application/json" \
  -d '{"name":"ACME Corp","participantId":"GLN::9977554433221","webhookUrl":"http://localhost:5080/dev/webhook-sink"}'

# 2. The seller sends an invoice
curl -X POST localhost:5080/api/v1/invoices -H "X-Api-Key: <seller apiKey>" \
  -H "Content-Type: application/json" -d @samples/send-invoice.json

# 3. Watch the events (invoice.received for the buyer, document.sent for the seller)
curl localhost:5080/dev/webhook-sink
```

`src/Compass.Api/Compass.Api.http` contains the same calls for Visual Studio, Rider and VS Code.

---

## 3. The API

Every call except `/health`, `/` and the API reference (`/scalar`, `/openapi/…`) needs one of these headers:

| Caller | Header | Can use |
|---|---|---|
| Your customer | `X-Api-Key: cmp_…` (or `Authorization: Bearer cmp_…`) | `/api/v1/invoices`, `/documents`, `/outbound`, `/inbox`, `/me`, `/lookup` |
| A partner (application) | `X-Partner-Key: cpk_…` | `/api/v1/partner/*` (only its own customers), `/lookup` |
| You (operator) | `X-Admin-Key` | `/api/v1/admin/*`, `/lookup` |
| AS4 gateway | `X-Gateway-Token` | `/api/v1/network/inbound` |

### API reference page

`/scalar` is an interactive reference of the API, generated from the code: every endpoint, what it
accepts and returns, and a **Test Request** button. To try a request, open *Authentication* on the page,
enter a key, and send. It has two documents:

| Document | Where | Contains |
|---|---|---|
| **Customers and partners** (`/openapi/v1.json`) | every environment, also on the server | Sending, inbox, the customer's own account and webhook, the partner API, lookup. This is the one to share with partner developers (for example Optimus). No admin endpoints and no admin key. |
| **Full** (`/openapi/full.json`) | **Development only**; 404 everywhere else | Everything, including the admin API and the endpoint the AS4 gateway calls. |

On a live server, *Test Request* sends **real** requests: with a real key it creates real customers and
sends real invoices. Use a test customer or the Test network for trying things out, and never enter the
admin key on the server's page. The page loads nothing from other sites: the Scalar files are served by
Compass itself, and Scalar's AI chat, telemetry and developer toolbar are turned off.

The text on the page comes from the `///` comments on the controllers: the first sentence is the title,
the rest the description. Keep them current when you change an endpoint.

### Sending

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/invoices` | Send a JSON invoice. Returns **202** with the message. Supports the `Idempotency-Key` header (up to 200 characters). |
| POST | `/api/v1/invoices/preview` | Check the invoice and return the computed totals and the UBL, without sending. `?format=xml` returns only the UBL. |
| POST | `/api/v1/documents?receiverId=…` | Send a ready-made UBL document (for example a Core Credit Note) unchanged. Body: XML. |
| GET | `/api/v1/outbound[/{id}]` | Status of sent messages: `Queued → Sending → Sent`, or `Retrying` / `Failed`. |
| GET | `/api/v1/outbound/{id}/ubl` and `/xhe` | The exact documents that were sent. |
| GET | `/api/v1/outbound/{id}/attachments[/{n}]` | The files sent with an invoice; `/{n}` downloads one. |
| POST | `/api/v1/outbound/{id}/retry` | Try a failed message again. |

Minimal invoice (the full example is `samples/send-invoice.json`):

```json
{
  "receiverId": "GLN::9977554433221",
  "invoice": {
    "invoiceNumber": "INV-2026-0001",
    "dueDate": "2026-12-02",
    "currency": "USD",
    "seller": { "name": "Gadgets R Us, Inc.", "address": { "city": "San Francisco", "state": "CA", "country": "US" } },
    "buyer":  { "name": "ACME Corp.",          "address": { "city": "Cleveland",     "state": "OH", "country": "US" } },
    "taxes":  [ { "categoryCode": "ST", "percent": 8.0 } ],
    "lines":  [ { "quantity": 10, "unitCode": "EA", "unitPrice": 25.00, "itemName": "Widget" } ]
  }
}
```

You don't send the seller's identifier: Compass fills in the customer's own Participant ID. The
buyer's identifier defaults to `receiverId`. Line amounts, allowances and charges, taxes given as a
`percent`, and all totals are computed for you.

#### Attachments (Extended Invoice)

Add `invoice.attachments` to send files with the invoice. Compass then sends a DBNAlliance
**Extended Invoice** instead of a Core Invoice. `attachmentMode` decides where the files go:

| `attachmentMode` | Where the files go | Document type sent | Use for |
|---|---|---|---|
| `embedded` (default) | Inside the invoice XML (`cac:AdditionalDocumentReference/cac:Attachment/cbc:EmbeddedDocumentBinaryObject`) | `…##DBNAlliance-1.0-data-Extended-embeddedattachments` | Supporting documents: timesheets, proof of delivery, contracts |
| `envelope` | Extra payloads 2, 3, … of the XHE envelope, after the invoice | `…##DBNAlliance-1.0-data-Extended-envelopeattachments` | A **PDF copy of the invoice** (`"isInvoiceCopy": true`), plus supporting documents |

```json
"attachmentMode": "embedded",
"invoice": {
  "...": "...",
  "attachments": [
    { "fileName": "timesheet-week-46.pdf", "mimeType": "application/pdf", "content": "<base64>",
      "id": "TIMESHEET-46", "documentType": "Timesheet", "description": "Signed timesheet for week 46" }
  ]
}
```

- **Rules.** `fileName`, `mimeType` and `content` (base64; a `data:` URL also works) are required.
  The limits are 10 MB per file, 25 MB per invoice and 20 files. The Extended Invoice profile forbids an image of
  the invoice inside the invoice, so `isInvoiceCopy` needs `envelope`. In the envelope, XML files with a namespace
  are included as XML, text (`text/*`, JSON, XML without a namespace) as text, and everything else as base64.
- **The receiver must accept the type.** Check with `GET /api/v1/lookup/{participantId}`. If the receiver
  didn't register the Extended type, the message fails at once with "does not accept document type".
- **Examples.** `samples/send-invoice-embedded-attachments.json` and `samples/send-invoice-envelope-attachments.json`,
  and the "Invoice attachments" folder in the Postman collection.

### Receiving

| Method | Path | Purpose |
|---|---|---|
| — | your webhook URL | `invoice.received`, `document.received`, `document.sent`, `document.failed`, `document.acknowledged`, `document.rejected` |
| GET | `/api/v1/inbox[?status=Received]` | Pull alternative to webhooks. |
| GET | `/api/v1/inbox/{id}/invoice` | A received invoice as Compass JSON (same shape as for sending). |
| GET | `/api/v1/inbox/{id}/ubl` and `/xhe` | The original documents. |
| GET | `/api/v1/inbox/{id}/attachments` | Files received with an invoice (embedded and envelope), with `downloadUrl`, `size` and `source`. |
| GET | `/api/v1/inbox/{id}/attachments/{n}` | Download one received file, with its own name and MIME type. |
| POST | `/api/v1/inbox/{id}/ack` | Mark as processed and send a DBNAlliance **Receipt Acknowledgement** to the sender. |
| PUT | `/api/v1/me/webhook` | Set or rotate the webhook URL and secret. `POST /api/v1/me/webhook/test` sends a test event. |

A partner's customers have no webhook of their own: their events go to the partner's webhook (see
*Partners* below and [docs/partner-webhooks.md](docs/partner-webhooks.md)).

An `invoice.received` event looks like this:

```json
{
  "id": "evt_…", "type": "invoice.received", "createdAt": "2026-11-02T07:38:38Z", "environment": "pilot",
  "customer": { "id": "cus_…", "participantId": "GLN::9977554433221" },
  "data": {
    "inboundId": "in_…", "kind": "invoice",
    "senderId": "US:EIN::224466889", "receiverId": "GLN::9977554433221",
    "documentTypeId": "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##DBNAlliance-1.0-data-Core",
    "documentNumber": "INV-2026-0001",
    "invoice": { "...": "same JSON shape as for sending, including totals and attachments (without content)" },
    "ublBase64": "PD94bWwg…",
    "links": { "ubl": "/api/v1/inbox/in_…/ubl", "attachments": "/api/v1/inbox/in_…/attachments", "acknowledge": "/api/v1/inbox/in_…/ack" }
  }
}
```

Webhooks never carry the files themselves. `ublBase64` is left out when the UBL is over 1 MB, for example because
of embedded files. Use the links instead.

Each webhook request carries `X-Compass-Event`, `X-Compass-Delivery` and
`X-Compass-Signature: t=<unix>,v1=<hex HMAC-SHA256(secret, "<t>.<body>")>`. Verify it like this:

```csharp
bool Verify(string secret, string header, string body)
{
    var parts = header.Split(',').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
    var t = long.Parse(parts["t"]);
    if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - t) > 300) return false;   // stale
    var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}"));
    return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(parts["v1"]), mac);
}
```

Return any 2xx to confirm. Failed deliveries are retried for about 11 hours.

### Network, lookup and admin

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/v1/network/inbound` | **The DBNAlliance network webhook.** The AS4 gateway POSTs each verified XHE envelope here, with `X-AS4-Message-Id` and `X-Sending-Access-Point`. It returns 200 once Compass has taken the message (problems are answered later with an MLR) and 5xx when the sender should retry. |
| GET | `/api/v1/lookup/{participantId}[?documentTypeId=…]` | Is this company on the network, which document types does it accept, and where is its Access Point? |
| GET | `/api/v1/admin/status` | Configuration summary and a go-live checklist. |
| POST/GET/PATCH/DELETE | `/api/v1/admin/customers[/{id}]` | Onboard and manage customers. Creating a customer returns its API key once. |
| POST | `/api/v1/admin/customers/{id}/rotate-key` | Issue a new API key. |
| POST | `/api/v1/admin/customers/{id}/register` and `/unregister` | Add or remove the customer in the SML and SMP (mTLS registration API). |
| GET | `/api/v1/admin/audit` | The audit log: who changed what, and when (SQL Server only). |
| POST/GET/PATCH | `/api/v1/admin/partners[/{id}]` | Create and manage partners. Creating one returns its partner key once. `PATCH {"active": false}` disables it. |
| POST | `/api/v1/admin/partners/{id}/rotate-key` | Issue a new partner key. |
| GET | `/api/v1/admin/customers?partnerId=ptn_…` | One partner's customers. |

### Partners (applications that bring their own customers)

A partner is an application, for example a billing platform, that uses Compass for its own customers:
its merchants, and the merchants' buyers. There are three levels:

```
Admin (you)  ──creates──▶  Partner (e.g. Optimus, one partner key)
                              ──creates──▶  Customers (each merchant and buyer, one API key each)
```

1. **You create the partner** (`POST /api/v1/admin/partners`) and give it the partner key, once, over
   a safe channel. The partner keeps it on its server (settings or environment variables), never in a
   browser or mobile app.
2. **The partner creates its customers** with the partner key, using the same requests as the admin
   customer API, under `/api/v1/partner`:

   | Method | Path | Purpose |
   |---|---|---|
   | GET | `/api/v1/partner` | The calling partner. |
   | POST/GET | `/api/v1/partner/customers` | Create a customer (returns its API key once), or list the partner's customers. |
   | GET/PATCH/DELETE | `/api/v1/partner/customers/{id}` | Read, change or delete one of its customers. |
   | POST | `/api/v1/partner/customers/{id}/rotate-key` | New API key for that customer. |
   | POST | `/api/v1/partner/customers/{id}/register` and `/unregister` | Add or remove that customer in the SML/SMP. |

3. **Each customer sends and receives with its own API key** (`X-Api-Key`), exactly like a customer you
   onboard yourself. The partner stores one key per customer and uses the merchant's key when the
   merchant sends.
4. **The partner receives its customers' events on one webhook.** Compass POSTs every event of every
   customer of the partner (`invoice.received` for its buyers, `document.sent`, `document.failed`,
   `document.acknowledged`, `document.rejected` for its merchants) to the partner's URL, signed with the
   partner's secret. Each event's `customer` says which customer it is about. The partner app then
   notifies its own users (in-app, email, SMS, push).

   | Method | Path | Purpose |
   |---|---|---|
   | PUT | `/api/v1/partner/webhook` | Set the URL (`""` turns it off) and get the signing secret; `"rotateSecret": true` issues a new one. |
   | POST | `/api/v1/partner/webhook/test` | Send a `webhook.test` event. |
   | GET | `/api/v1/partner/webhook/deliveries` | The last deliveries and their status. |

   Example requests the partner app receives, and a sample receiver: [docs/partner-webhooks.md](docs/partner-webhooks.md).

Rules Compass enforces:
- A partner sees and changes **only its own customers**. Anyone else's customer answers 404, as if it
  did not exist. A partner cannot move customers or see other partners.
- The partner key **cannot send invoices, read an inbox or use the admin API**. Only customer keys do
  that.
- A Participant ID can belong to only one customer on Compass. If it is already used, by another
  partner's customer or one you manage, creating it answers 409.
- **Disabling a partner** stops the partner key only. Its customers keep sending and receiving with
  their own keys, so invoices do not stop unexpectedly. To stop a customer, set it inactive (`PATCH
  … {"active": false}`) or delete it.
- A partner's customers have **no webhook of their own**: a `webhookUrl` for them is refused (400),
  and `PUT /api/v1/me/webhook` answers 409. Their events go only to the partner's webhook.
- Disabling a partner does not stop its webhook: its customers' events keep arriving.
- Customers you create with the admin key have no partner, and only you manage them. They keep their
  own webhook.
- Everything a partner does is in the audit log with the partner as the actor (`actorId=ptn_…`).

The Postman collection `postman/Compass Partner API.postman_collection.json` walks through the whole
flow: create a partner, create a merchant and a buyer, send an invoice, read the inbox.

#### Audit log

With SQL Server storage, Compass records every change to a customer in the `AuditLogs` table. Each
entry holds the time, who did it, the action, the customer it concerns, what changed, and the caller's
IP address. Entries are only ever added; there is no API to change or delete them.

| Action | When |
|---|---|
| `customer.created` | Admin or partner onboards a customer. |
| `customer.updated` | Admin or partner changes name, contact email, webhook URL, receipt setting or active flag, or the customer changes its own webhook (`PUT /api/v1/me/webhook`). Only the fields that changed, as `{ "from", "to" }`. A request that changes nothing is not recorded. |
| `customer.deleted` | Admin or partner deletes a customer. |
| `customer.key_rotated` | Admin or partner issues a new API key (only the display prefixes are recorded). |
| `customer.registered` / `customer.registration_failed` | SML/SMP registration, with each step's result. |
| `customer.unregistered` / `customer.unregistration_failed` | SML/SMP removal, with each step's result. |
| `partner.created` / `partner.updated` | Admin creates a partner or changes its name or contact email, or the partner changes its webhook URL or secret (`PUT /api/v1/partner/webhook`; a new secret appears only as `"rotated"`). |
| `partner.disabled` / `partner.enabled` | Admin turns the partner key off or on again. |
| `partner.key_rotated` | Admin issues a new partner key (only the display prefixes are recorded). |
| `data.imported_from_json` | `import-json` copied data into SQL Server (who ran it, on which machine, how many records). |

The actor is `admin` (the admin key), `partner` (with the partner ID), `customer` (with the customer ID) or `system`. Secrets are never
recorded: no API keys, and a new webhook secret appears only as `"rotated"`. Invoices are not in the
audit log; they have their own history in the outbound and inbound lists.

```bash
# Everything about one customer, newest first
curl -H "X-Admin-Key: <admin key>" "https://<your-server>/api/v1/admin/audit?targetId=cus_…"
# Filters: targetType, targetId, action, actorId, from, to (ISO dates), limit (max 1000)
# Next page: beforeId=<the last id you received>
```

If an entry cannot be written (for example the database is briefly unreachable), the change itself
still succeeds and the problem is written to the application log. Failing the request would make the
caller try again and, for example, create the customer twice. With JSON storage there is no audit log,
and the endpoint answers 409.

---

## 4. Going live

1. **Get accredited.** Become a DBNAlliance Access Point and generate your CSR (see *DBNAlliance
   Generating a CSR with OpenSSL v1.1.pdf*). You receive Test or Pilot certificates first, then
   Production certificates.
2. **Run the AS4 gateway.** See [`gateway/phase4/README.md`](gateway/phase4/README.md). Put your AP
   key store at `gateway/phase4/keys/ap.p12`, publish `/as4` over HTTPS on port 443, then:
   ```bash
   cp .env.example .env    # fill in
   docker compose up --build
   ```
3. **Configure Compass** (environment variables use `__`, for example `Compass__Transport__Mode`):
   - `Compass:Transport:Mode = Phase4Gateway`, and `Phase4Token`
   - `Compass:Security:AdminApiKey`, `GatewayToken`
   - `Compass:AccessPoint:ServiceProviderId`, `TechnicalContact`, `As4EndpointUrl`
   - `Compass:Discovery:SmpTrustAnchorFiles`: the DBNAlliance CA certificates. In Production, also
     set `AllowUntrustedSmpSigner = false` and `CheckRevocation = true`.
   - `Compass:Registration`: the AP client certificate (`.p12`), the SMP URL, and the requestor name
     and email.
4. **Onboard customers.** Use `POST /api/v1/admin/customers` with `"registerOnNetwork": true`, then
   give each customer its API key and webhook secret.
5. **Test on Pilot or Test** with another Access Point. Then switch `Compass:Environment` to
   `Production` and the gateway to `dbnalliance.stage=prod`. Compass refuses to start in Production
   with the Loopback transport or with untrusted SMP signers allowed.
6. **Use SQL Server for the data.** Set `Compass:Storage:Provider = SqlServer` and the connection string
   `ConnectionStrings:Compass` (environment variable `ConnectionStrings__Compass`; never commit it).
   By default Compass applies database migrations when it starts. To have a DBA apply them instead, set
   `Compass:Storage:MigrateOnStartup = false` and give them the script from
   `dotnet ef migrations script --idempotent --project src/Compass.Api`. The default provider is still
   `Json` (data in memory and JSON files, one instance only), so existing installations keep working
   until they switch. Documents (UBL, XHE envelopes and their attachments) stay as files in
   `Compass:DataDirectory` with either provider, so back up that folder as well as the database.

### Moving an existing installation from JSON files to SQL Server

The `import-json` command copies `partners.json` (if there is one), `customers.json`, `outbound.json`, `inbound.json` and `webhooks.json`
into SQL Server with the same IDs, API key hashes (existing API keys keep working), dates and statuses.
It only reads the JSON files, skips records that are already in the database (safe to run again), writes
everything in one transaction (all or nothing) and then reads every record back to verify it.
Customers deleted earlier that still have messages are kept as deleted customers, so their history
stays linked. The documents folder is not copied: it stays where it is and is used as before.

1. Put the database settings in the server's `appsettings.Production.json` (or environment variables),
   but leave `Compass:Storage:Provider` on `Json` for now:
   ```json
   { "ConnectionStrings": { "Compass": "Server=.;Database=Compass;Trusted_Connection=True;TrustServerCertificate=True" } }
   ```
   With Windows login the IIS application pool identity (for example `IIS AppPool\Compass`) needs a SQL
   login with rights on the database (db_owner, or db_ddladmin + db_datareader + db_datawriter).
2. Stop the site (so nothing new arrives during the copy) and back up the data folder.
3. From the site folder, check first, then import:
   ```bash
   dotnet Compass.Api.dll import-json --dry-run
   dotnet Compass.Api.dll import-json
   ```
   It creates the tables if needed, prints the counts (in JSON / imported / already there) and any
   warnings, and ends with "Import completed and verified". `--from <folder>` reads JSON files from
   another folder (default: `Compass:DataDirectory`).
4. Set `Compass:Storage:Provider` to `SqlServer` and start the site. Check that a customer's API key
   works and that its sent invoices are listed.

To go back, set the provider to `Json` again: the JSON files were not changed. Anything received or
sent while on SQL Server is only in the database, so go back only right after the switch.

---

## 5. Project layout

```
src/Compass.Api/
  ApiDocs.cs        API reference: the OpenAPI documents (public and Development-only full) and the Scalar page
  Controllers/      REST endpoints (invoices, inbox, network webhook, lookup, admin, partner, dev webhook sink);
                    CustomerManagementController holds the customer endpoints shared by admin and partner
  Dbna/             Spec constants, Participant ID rules, SML DNS-name hashing, the 204 identifier schemes
  Ubl/              JSON model ⇄ UBL 2.3 Core Invoice, totals, code lists, MLR + Receipt Acknowledgement
  Xhe/              XHE envelope writer and validating parser
  Discovery/        DNS NAPTR client (SML), SMP 2.0 client with XML-signature checks, route resolution
  Transport/        IAccessPointTransport: Phase4GatewayTransport (production), LoopbackTransport (dev)
  Services/         Outbound queue and dispatcher (AS4-profile retries), inbound processor, webhooks, folder watcher,
                    AuditTrail (writes audit entries)
  Registration/     DBNAlliance SML/SMP mTLS registration API client
  Storage/          ICompassStore, JsonFileStore, document files, audit log interface (AuditLog.cs)
  Storage/Sql/      SQL Server store (EF Core): CompassDbContext, SqlCompassStore, SqlAuditLog, JsonImporter, Migrations/
  Security/         API key, admin key and gateway token authentication
docs/partner-webhooks.md   What a partner app receives on its webhook: every event, with examples, and a sample receiver
gateway/phase4/     phase4 AS4 gateway + Compass bridge (send servlet, inbound forwarder), Dockerfile
tests/Compass.SelfTests/   Test runner: spec checks + storage checks (JSON, and SQL Server with COMPASS_TEST_SQL)
scripts/smoke-test.sh      End-to-end test in Loopback mode
samples/send-invoice.json  The Core Invoice example from the spec, as Compass JSON
```

---

## 6. Design notes and current limits

- **Why AS4 runs in a gateway.** AS4 is a heavy protocol (WS-Security over MIME, AES-GCM, signed
  receipts) and it has to work byte for byte with other Access Points. phase4 already implements
  the DBNAlliance AS4 profile. Rewriting it in C# without interoperability tests would be risky. The
  `IAccessPointTransport` interface lets you swap in another gateway later (Holodeck, Domibus, or a
  native implementation).
- **Inbound without the bridge.** If you run a stock phase4 server, set `Compass:Inbound:WatchFolder`
  to its storage folder. Compass will then pick up the `*.xhe` files it writes. Message Level
  Responses need the AS4 message ID, so they are only sent when the bridge is used.
- **Validation.** Compass checks the Core Invoice rules it relies on: required fields, ISO 4217
  currencies, ISO 3166 countries, UBL 2.3 element order, profile identifiers, and arithmetic. It does
  not run the full XSD or the published schematrons. Add that in `InboundProcessor.ValidateInvoice` if
  you need it.
- **SMP signatures** are checked with .NET `SignedXml`. OASIS SMP 2.0 signs with Canonical XML 1.1,
  which .NET does not ship. Compass maps it to Canonical XML 1.0, which gives identical output for SMP
  documents because they contain no `xml:id` or `xml:base` attributes. The self tests check this.
- **Storage.** Both stores behave the same; the self tests run one set of checks against each. In SQL
  Server, deleting a customer is a soft delete: the row and its message history stay, the customer
  disappears from the API, its key stops working, and its Participant ID can be onboarded again.
  Documents the Access Point sends itself (Message Level Responses) have no customer, and their
  "in reply to" may be an AS4 message ID, so those two columns are indexed but not foreign keys.
- **Culture.** Compass formats and parses amounts, dates and identifiers with the invariant culture,
  whatever the server's regional settings (`Program.cs`). It no longer runs globalization-invariant,
  because the SQL Server client library does not support that mode.
- **Not covered yet:**
  - XHE payload encryption. It's optional in the spec, and encrypted payloads are passed through to the
    customer as-is.
  - Remittance Advice mapping. It can be sent as raw UBL through `/documents`.
  - Extended Invoice fields beyond the Core ones. Compass writes the Core fields plus attachments.
  - Hosting your own SMP. Compass uses the DBNAlliance registration API instead.
- **Receiving attachments needs registration.** Compass reads both attachment types. Partners only send
  them once the two Extended types are in `Compass:Registration:DocumentTypes` (the list replaces the
  defaults, so include the defaults) and the customer is registered again.
- **Envelope attachments vs. the published XHE schematron.** The XHE profile (sections 5.3 and 6) allows
  attachment payloads with any IANA MIME type and without CustomizationID/ProfileID. The published
  `DBNA_XHE.sch` asserts `application/xml`, CustomizationID and ProfileID on *every* payload. The profile
  states that its text wins over supporting artefacts, so Compass follows the profile. Confirm with the
  first live envelope test.
- **Points to confirm during onboarding:**
  - The format of the `CN` in DBNAlliance AP certificates. The bridge passes it on as the sending
    Access Point's identifier for MLRs.
  - Which trust store to use for each stage. The phase4 demo code uses the Pilot store everywhere.
  - The Receipt Acknowledgement root element. The profile's table names `DocumentStatus`, but its
    document type ID is `ApplicationResponse`. Compass follows the ID.
