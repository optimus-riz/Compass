# phase4 AS4 gateway with the Compass bridge

Compass handles the business side: customers, JSON, UBL, XHE, discovery and webhooks. The
DBNAlliance AS4 transport between Access Points is handled by **phase4**
(<https://github.com/phax/phase4>), an Apache-2.0 Java AS4 implementation that ships a DBNAlliance
profile (`phase4-profile-dbnalliance`, `phase4-dbnalliance-client`, `phase4-dbnalliance-servlet`).

This folder adds two small classes to phase4's `phase4-dbnalliance-server-webapp`:

| File | Direction | What it does |
|---|---|---|
| `CompassSendServlet.java` (`POST /compass/send`) | Compass → network | Receives the XHE envelope that Compass built and sends it unchanged with `Phase4DBNAllianceSender.xheBuilder()`. That covers the SMP lookup, the receiver certificate check, signing, encryption and the receipt check. Returns phase4's JSON sending report. Unlike the demo `/api/sendas4` endpoint, it builds proper DBNAlliance identifiers and keeps the scheme's case (e.g. `US:EIN::123`): the DBNAlliance shared SMP answers with the case it stored, and phase4 compares it case-sensitively. |
| `CompassForwardingIncomingXHEHandlerSPI.java` | network → Compass | Called after phase4 has verified and decrypted an inbound AS4 message. POSTs the XHE to `{compass.url}/api/v1/network/inbound` with `X-Gateway-Token`, `X-AS4-Message-Id` and `X-Sending-Access-Point`. If Compass fails, the AS4 exchange fails too, so the sender retries. |

```
Compass ──POST /compass/send (XHE)──▶ phase4 ──AS4──▶ receiver AP
Compass ◀──POST /api/v1/network/inbound (XHE)── phase4 ◀──AS4── sender AP
```

## Build and run

```bash
docker build -t compass-as4-gateway gateway/phase4      # clones phase4 4.8.4, adds the bridge, builds the WAR
# or, from the repository root, both services together:
docker compose up --build
```

The Dockerfile:

1. Clones phase4 at tag `phase4-parent-pom-4.8.4`.
2. Copies the two classes and the SPI registration into `phase4-dbnalliance-server-webapp`.
3. Replaces its `application.properties` and adds the servlet to `web.xml` (`patch-web-xml.sh`).
4. Builds with Maven and runs the WAR in Tomcat 11 on port 8080.

To build by hand, apply the same four steps to a phase4 checkout and run
`mvn -pl phase4-dbnalliance-server-webapp -am package`.

## Configuration

Settings live in `application.properties`. Any of them can be overridden with `-D` system
properties (see `JAVA_OPTS` in `docker-compose.yml`).

| Property | Value |
|---|---|
| `dbnalliance.stage` | `pilot`, `test` or `prod`. Must match `Compass:Environment`. |
| `dbnalliance.seatid` | Your AP seat ID (CN of your AP certificate). Used as the AS4 From party. |
| `phase4.endpoint.address` | Your public AS4 URL, e.g. `https://as4.example.com/as4`. |
| `phase4.api.requiredtoken` | Must equal `Compass:Transport:Phase4Token`. |
| `compass.url` / `compass.gatewaytoken` | Where Compass runs, and `Compass:Security:GatewayToken`. |
| `org.apache.wss4j.crypto.merlin.keystore.*` | Your AP certificate and private key (PKCS#12), mounted at `/keys/ap.p12`. |
| `org.apache.wss4j.crypto.merlin.truststore.*` | The DBNAlliance trust store for your stage (shipped inside `dbnalliance-commons`). |

Expose `/as4` to the internet over HTTPS on port 443. Keep `/compass/send` internal: only Compass
should be able to reach it.

## Status

These two classes were written against the phase4 4.8.x sources (the APIs used are the ones in
`phase4-dbnalliance-server-webapp` and `phase4-dbnalliance-client`). They were **not** compiled in the
environment where Compass was built, because Maven Central was not reachable there. Expect to fix
small things on the first `mvn package`, and test against another Access Point on the Pilot network
before going live.
