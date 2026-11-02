package com.compass.gateway;

import java.net.URI;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.security.cert.X509Certificate;
import java.time.Duration;

import org.jspecify.annotations.NonNull;
import org.jspecify.annotations.Nullable;
import org.slf4j.Logger;

import com.helger.annotation.Nonempty;
import com.helger.annotation.style.IsSPIImplementation;
import com.helger.dbnalliance.xhe.DBNAllianceXHEData;
import com.helger.http.header.HttpHeaderMap;
import com.helger.phase4.dbnalliance.server.APConfig;
import com.helger.phase4.dbnalliance.servlet.IPhase4DBNAllianceIncomingXHEHandlerSPI;
import com.helger.phase4.ebms3header.Ebms3UserMessage;
import com.helger.phase4.error.AS4ErrorList;
import com.helger.phase4.incoming.IAS4IncomingMessageMetadata;
import com.helger.phase4.incoming.IAS4IncomingMessageState;
import com.helger.phase4.logging.Phase4LoggerFactory;
import com.helger.security.certificate.CertificateHelper;
import com.helger.xhe.v10.XHE10XHEType;

/**
 * Compass bridge, inbound direction (Corner 3 to Corner 4).
 * <p>
 * phase4 has already verified the AS4 signature, decrypted and decompressed the payload and checked
 * the XHE envelope when this handler is called. The handler forwards the raw XHE bytes to Compass
 * ({@code POST {compass.url}/api/v1/network/inbound}). If Compass cannot take the message (network
 * error or HTTP 5xx) an exception is thrown, which makes phase4 answer with an ebMS error so that the
 * sending Access Point retries.
 * <p>
 * Configuration (application.properties or environment):
 * <ul>
 * <li>{@code compass.url} - e.g. {@code http://compass:8080}</li>
 * <li>{@code compass.gatewaytoken} - must equal Compass:Security:GatewayToken</li>
 * </ul>
 * Register it in {@code META-INF/services/com.helger.phase4.dbnalliance.servlet.IPhase4DBNAllianceIncomingXHEHandlerSPI}
 * instead of the demo {@code StoringDBNAllianceIncomingXHEHandlerSPI}.
 */
@IsSPIImplementation
public class CompassForwardingIncomingXHEHandlerSPI implements IPhase4DBNAllianceIncomingXHEHandlerSPI
{
  private static final Logger LOGGER = Phase4LoggerFactory.getLogger (CompassForwardingIncomingXHEHandlerSPI.class);
  private static final HttpClient HTTP = HttpClient.newBuilder ().connectTimeout (Duration.ofSeconds (10)).build ();

  public void handleIncomingXHE (@NonNull final IAS4IncomingMessageMetadata aMessageMetadata,
                                 @NonNull final HttpHeaderMap aHeaders,
                                 @NonNull final Ebms3UserMessage aUserMessage,
                                 final byte @NonNull [] aXHEBytes,
                                 @NonNull final XHE10XHEType aXHE,
                                 @NonNull final DBNAllianceXHEData aDBNAllianceXHE,
                                 @NonNull final IAS4IncomingMessageState aIncomingState,
                                 @NonNull final AS4ErrorList aProcessingErrorMessages) throws Exception
  {
    final String sCompassUrl = APConfig.getConfig ().getAsString ("compass.url");
    final String sToken = APConfig.getConfig ().getAsString ("compass.gatewaytoken");
    if (sCompassUrl == null || sToken == null)
      throw new IllegalStateException ("compass.url and compass.gatewaytoken must be configured");

    final String sAS4MessageID = aUserMessage.getMessageInfo ().getMessageId ();
    final X509Certificate aC2Cert = aIncomingState.getSigningCertificate ();
    final String sC2 = aC2Cert == null ? "" : CertificateHelper.getSubjectCN (aC2Cert);

    LOGGER.info ("Forwarding DBNAlliance message " + sAS4MessageID + " (C1 " +
                 aDBNAllianceXHE.getFromPartyAsIdentifier ().getURIEncoded () + " -> C4 " +
                 aDBNAllianceXHE.getToPartyAsIdentifier ().getURIEncoded () + ", C2 " + sC2 + ") to Compass");

    final HttpRequest aRequest = HttpRequest.newBuilder (URI.create (sCompassUrl.replaceAll ("/+$", "") + "/api/v1/network/inbound"))
                                            .timeout (Duration.ofSeconds (60))
                                            .header ("Content-Type", "application/xml")
                                            .header ("X-Gateway-Token", sToken)
                                            .header ("X-AS4-Message-Id", sAS4MessageID)
                                            .header ("X-Sending-Access-Point", sC2)
                                            .POST (HttpRequest.BodyPublishers.ofByteArray (aXHEBytes))
                                            .build ();

    final HttpResponse <String> aResponse = HTTP.send (aRequest, HttpResponse.BodyHandlers.ofString ());
    if (aResponse.statusCode () >= 300)
      throw new IllegalStateException ("Compass answered HTTP " + aResponse.statusCode () + ": " + aResponse.body ());

    // HTTP 200 means Compass owns the message now. Message level problems (unknown recipient, invalid
    // invoice, ...) are answered asynchronously by Compass with a Message Level Response.
    LOGGER.info ("Compass accepted " + sAS4MessageID + ": " + aResponse.body ());
  }

  public void processAS4ResponseMessage (@NonNull final IAS4IncomingMessageMetadata aIncomingMessageMetadata,
                                         @NonNull final IAS4IncomingMessageState aIncomingState,
                                         @NonNull @Nonempty final String sResponseMessageID,
                                         final byte @Nullable [] aResponseBytes,
                                         final boolean bResponsePayloadIsAvailable)
  {
    // Not used: DBNAlliance AS4 is one-way push.
  }
}
