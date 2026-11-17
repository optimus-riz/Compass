package com.compass.gateway;

import java.io.IOException;
import java.nio.charset.StandardCharsets;

import org.jspecify.annotations.NonNull;
import org.slf4j.Logger;

import com.helger.base.io.stream.StreamHelper;
import com.helger.base.string.StringHelper;
import com.helger.base.timing.StopWatch;
import com.helger.base.wrapper.Wrapper;
import com.helger.dbnalliance.commons.EDBNAllianceStage;
import com.helger.dbnalliance.commons.security.DBNAllianceTrustStores;
import com.helger.peppolid.IDocumentTypeIdentifier;
import com.helger.peppolid.IParticipantIdentifier;
import com.helger.peppolid.IProcessIdentifier;
import com.helger.peppolid.factory.SimpleIdentifierFactory;
import com.helger.phase4.client.IAS4ClientBuildMessageCallback;
import com.helger.phase4.dbnalliance.Phase4DBNAllianceSender;
import com.helger.phase4.dbnalliance.Phase4DBNAllianceSendingReport;
import com.helger.phase4.dbnalliance.server.APConfig;
import com.helger.phase4.logging.Phase4LoggerFactory;
import com.helger.phase4.model.message.AS4UserMessage;
import com.helger.phase4.model.message.AbstractAS4Message;
import com.helger.phase4.profile.dbnalliance.Phase4DBNAllianceHttpClientSettings;
import com.helger.phase4.sender.EAS4UserMessageSendResult;
import com.helger.phase4.util.Phase4Exception;
import com.helger.smpclient.bdxr2.BDXR2ClientReadOnly;
import com.helger.smpclient.url.dns.DBNAURLProviderSMP;

import jakarta.servlet.http.HttpServlet;
import jakarta.servlet.http.HttpServletRequest;
import jakarta.servlet.http.HttpServletResponse;

/**
 * Compass bridge, outbound direction (Corner 2 to Corner 3).
 * <p>
 * {@code POST /compass/send} with the XHE envelope built by Compass as body and these headers:
 * <ul>
 * <li>{@code X-Token} - must equal {@code phase4.api.requiredtoken}</li>
 * <li>{@code X-Compass-Sender} / {@code X-Compass-Receiver} - "{scheme}::{value}", e.g. "US:EIN::123456789"</li>
 * <li>{@code X-Compass-DocType} - "bdx-docid-qns::urn:oasis:...##DBNAlliance-1.0-data-Core"</li>
 * <li>{@code X-Compass-Process} - e.g. "bdx:noprocess"</li>
 * </ul>
 * phase4 looks the receiver up in the SML/SMP of the configured stage, checks the receiver AP certificate,
 * signs, encrypts and sends the AS4 message and waits for the signed receipt. The response is phase4's
 * JSON sending report (overallSuccess, as4MessageId, c3EndpointUrl, as4ResponseErrors, ...).
 * <p>
 * Unlike the demo {@code /api/sendas4} endpoint of phase4-dbnalliance-server-webapp, this servlet uses
 * DBNAlliance identifiers ({@code Phase4DBNAllianceSender.IF}) and sends the XHE unchanged, so the XHE
 * header ID that Compass tracks is the one the receiver sees.
 * <p>
 * Register in web.xml:
 *
 * <pre>
 * &lt;servlet&gt;
 *   &lt;servlet-name&gt;CompassSendServlet&lt;/servlet-name&gt;
 *   &lt;servlet-class&gt;com.compass.gateway.CompassSendServlet&lt;/servlet-class&gt;
 * &lt;/servlet&gt;
 * &lt;servlet-mapping&gt;
 *   &lt;servlet-name&gt;CompassSendServlet&lt;/servlet-name&gt;
 *   &lt;url-pattern&gt;/compass/send&lt;/url-pattern&gt;
 * &lt;/servlet-mapping&gt;
 * </pre>
 */
public class CompassSendServlet extends HttpServlet
{
  private static final Logger LOGGER = Phase4LoggerFactory.getLogger (CompassSendServlet.class);

  @Override
  protected void doPost (final HttpServletRequest aRequest, final HttpServletResponse aResponse) throws IOException
  {
    final String sExpectedToken = APConfig.getPhase4ApiRequiredToken ();
    final String sToken = aRequest.getHeader ("X-Token");
    if (StringHelper.isEmpty (sExpectedToken) || !sExpectedToken.equals (sToken))
    {
      aResponse.sendError (HttpServletResponse.SC_UNAUTHORIZED, "Invalid X-Token");
      return;
    }

    final String sSender = aRequest.getHeader ("X-Compass-Sender");
    final String sReceiver = aRequest.getHeader ("X-Compass-Receiver");
    final String sDocType = aRequest.getHeader ("X-Compass-DocType");
    final String sProcess = aRequest.getHeader ("X-Compass-Process");
    final byte [] aXHEBytes = StreamHelper.getAllBytes (aRequest.getInputStream ());
    if (StringHelper.isEmpty (sSender) || StringHelper.isEmpty (sReceiver) || StringHelper.isEmpty (sDocType) ||
        StringHelper.isEmpty (sProcess) || aXHEBytes == null || aXHEBytes.length == 0)
    {
      aResponse.sendError (HttpServletResponse.SC_BAD_REQUEST,
                           "X-Compass-Sender, X-Compass-Receiver, X-Compass-DocType, X-Compass-Process and a body are required");
      return;
    }

    final EDBNAllianceStage eStage = APConfig.getStage ();
    final String sMySeatID = APConfig.getMySeatID ();
    final Phase4DBNAllianceSendingReport aReport = new Phase4DBNAllianceSendingReport (eStage.getSML ().getZoneName ());
    aReport.setSenderPartyID (sMySeatID);

    EAS4UserMessageSendResult eResult = null;
    boolean bExceptionCaught = false;
    final StopWatch aSW = StopWatch.createdStarted ();
    try
    {
      final IParticipantIdentifier aSenderID = _participant (sSender);
      final IParticipantIdentifier aReceiverID = _participant (sReceiver);
      final IDocumentTypeIdentifier aDocTypeID = _docType (sDocType);
      final IProcessIdentifier aProcessID = Phase4DBNAllianceSender.IF.createProcessIdentifier (null, sProcess);
      aReport.setSenderID (aSenderID);
      aReport.setReceiverID (aReceiverID);
      aReport.setDocTypeID (aDocTypeID);
      aReport.setProcessID (aProcessID);

      LOGGER.info ("Compass send " + aRequest.getHeader ("X-Compass-Message-Id") + ": " + sSender + " -> " + sReceiver +
                   " on " + eStage);

      final BDXR2ClientReadOnly aSMPClient = new BDXR2ClientReadOnly (DBNAURLProviderSMP.INSTANCE.getSMPURIOfParticipant (aReceiverID,
                                                                                                                          eStage.getSML ()
                                                                                                                                .getZoneName ()));
      // TODO use the DBNAlliance trust store of your stage (same TODO as upstream phase4).
      aSMPClient.setTrustStore (DBNAllianceTrustStores.Config2023.TRUSTSTORE_PILOT);

      final Wrapper <Phase4Exception> aCaughtEx = new Wrapper <> ();
      eResult = Phase4DBNAllianceSender.xheBuilder ()
                                       .httpClientFactory (new Phase4DBNAllianceHttpClientSettings ())
                                       .documentTypeID (aDocTypeID)
                                       .processID (aProcessID)
                                       .senderParticipantID (aSenderID)
                                       .receiverParticipantID (aReceiverID)
                                       .fromPartyID (sMySeatID)
                                       .payload (aXHEBytes)
                                       .apCAChecker (DBNAllianceTrustStores.Config2023.PILOT_CA)
                                       .smpClient (aSMPClient)
                                       .endpointURLConsumer (aReport::setC3EndpointURL)
                                       .technicalContactConsumer (aReport::setC3TechnicalContact)
                                       .certificateConsumer ( (aAPCertificate, aCheckDT, eCertCheckResult) -> {
                                         aReport.setC3Cert (aAPCertificate);
                                         aReport.setC3CertCheckDT (aCheckDT);
                                         aReport.setC3CertCheckResult (eCertCheckResult);
                                       })
                                       .buildMessageCallback (new IAS4ClientBuildMessageCallback ()
                                       {
                                         public void onAS4Message (@NonNull final AbstractAS4Message <?> aMsg)
                                         {
                                           if (aMsg instanceof AS4UserMessage aUserMsg)
                                           {
                                             aReport.setAS4MessageID (aUserMsg.getEbms3UserMessage ().getMessageInfo ().getMessageId ());
                                             aReport.setAS4ConversationID (aUserMsg.getEbms3UserMessage ()
                                                                                   .getCollaborationInfo ()
                                                                                   .getConversationId ());
                                           }
                                         }
                                       })
                                       .signalMsgConsumer ( (aSignalMsg, aMessageMetadata, aState) -> aReport.setAS4ReceivedSignalMsg (aSignalMsg))
                                       .soapFaultConsumer ( (sMessageID, aSoapFault, aSentMsg) -> aReport.setAS4SoapFault (aSoapFault))
                                       .sendMessageAndCheckForReceipt (aCaughtEx::set);
      aReport.setAS4SendingResult (eResult);
      if (aCaughtEx.isSet ())
      {
        LOGGER.error ("Error sending DBNAlliance message via AS4", aCaughtEx.get ());
        aReport.setAS4SendingException (aCaughtEx.get ());
        bExceptionCaught = true;
      }
    }
    catch (final Exception ex)
    {
      LOGGER.error ("Error sending DBNAlliance message via AS4", ex);
      aReport.setAS4SendingException (ex);
      bExceptionCaught = true;
    }
    finally
    {
      aSW.stop ();
      aReport.setOverallDurationMillis (aSW.getMillis ());
    }

    final boolean bSendingSuccess = eResult != null && eResult.isSuccess ();
    aReport.setSendingSuccess (bSendingSuccess);
    aReport.setOverallSuccess (bSendingSuccess && !bExceptionCaught);

    aResponse.setStatus (HttpServletResponse.SC_OK);
    aResponse.setContentType ("application/json");
    aResponse.setCharacterEncoding (StandardCharsets.UTF_8.name ());
    aResponse.getWriter ().write (aReport.getAsJsonString ());
  }

  /**
   * "US:EIN::123456789" to a DBNAlliance participant identifier. The scheme keeps the case Compass sends
   * (the Appendix A spelling, e.g. "US:EIN", "DUNS", "GLN"): phase4 compares the scheme in the SMP response
   * case-sensitively, and the DBNAlliance shared SMP answers with the case it stored, not the case requested.
   */
  private static IParticipantIdentifier _participant (final String s)
  {
    final int i = s.indexOf ("::");
    if (i <= 0)
      throw new IllegalArgumentException ("Participant ID must be '{scheme}::{value}': " + s);
    return Phase4DBNAllianceSender.IF.createParticipantIdentifier (s.substring (0, i), s.substring (i + 2));
  }

  /** "bdx-docid-qns::urn:...##DBNAlliance-1.0-data-Core" to a document type identifier. */
  private static IDocumentTypeIdentifier _docType (final String s)
  {
    final int i = s.indexOf ("::");
    if (i <= 0)
      throw new IllegalArgumentException ("Document type must be '{scheme}::{value}': " + s);
    return SimpleIdentifierFactory.INSTANCE.createDocumentTypeIdentifier (s.substring (0, i), s.substring (i + 2));
  }
}
