using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using VmManager.Agent.Services.Rdp.Crypto;

namespace VmManager.Agent.Services.Rdp;

public sealed class ClientCredSspHandler
{
    private readonly ILogger<ClientCredSspHandler> _logger;

    public ClientCredSspHandler(ILogger<ClientCredSspHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public async Task<(
        SslStream Stream,
        string? SniHostname,
        X509Certificate2 Certificate
    )> PerformTlsHandshakeAsync(
        Stream clientStream,
        CertificateFactory certificateFactory,
        Func<string, bool> isKnownHost,
        CancellationToken cancellationToken
    )
    {
        string? sniHostname = null;
        X509Certificate2? chosen = null;

        SslStream sslStream = new SslStream(clientStream, leaveInnerStreamOpen: false);
        SslServerAuthenticationOptions options = new SslServerAuthenticationOptions
        {
            // Present a certificate whose name matches the SNI hostname, so Windows
            // will save/reuse the RDP credential ("Remember me").
            ServerCertificateSelectionCallback = (_, hostName) =>
            {
                sniHostname = hostName;
                chosen = certificateFactory.GetCertificateForHost(hostName, isKnownHost);
                return chosen;
            },
        };

        using CancellationTokenSource tlsCts = RdpTimeouts.CreateLinked(
            cancellationToken,
            RdpTimeouts.Tls
        );
        await sslStream.AuthenticateAsServerAsync(options, tlsCts.Token);
        chosen ??= certificateFactory.GetCertificate();
        _logger.LogDebug(
            "Client TLS handshake complete: {Protocol}, SNI={Sni}, certSubject={Subject}",
            sslStream.SslProtocol,
            sniHostname,
            chosen.Subject
        );

        return (sslStream, sniHostname, chosen);
    }

    public async Task<ClientAuthResult> PerformNtlmExchangeAsync(
        SslStream clientSsl,
        X509Certificate2 certificate,
        CancellationToken connectionToken
    )
    {
        using CancellationTokenSource ntlmCts = RdpTimeouts.CreateLinked(
            connectionToken,
            RdpTimeouts.Ntlm
        );
        CancellationToken cancellationToken = ntlmCts.Token;

        // Read NTLM NEGOTIATE (Type 1) wrapped in CredSSP TSRequest.
        // When mstsc replays a SAVED credential ("Remember me") it does not send bare
        // NTLM - it wraps NTLM inside an SPNEGO NegTokenInit (offering Kerberos + NTLM).
        // The challenge and the completion must then be wrapped in SPNEGO too, otherwise
        // the client aborts the handshake with SEC_E_INVALID_TOKEN.
        _logger.LogDebug("Waiting for client NTLM Type 1 (NEGOTIATE)...");
        byte[] credSspNeg = await X224Handler.ReadAvailableAsync(clientSsl, cancellationToken);
        _logger.LogDebug(
            "Received CredSSP NEGOTIATE: {Length} bytes, hex={Hex}",
            credSspNeg.Length,
            Convert.ToHexString(credSspNeg, 0, Math.Min(64, credSspNeg.Length))
        );

        bool spnego = ContainsSpnegoOid(credSspNeg);

        int negOffset = NtlmType3Parser.FindNtlmssp(credSspNeg);
        if (negOffset < 0)
        {
            _logger.LogWarning(
                "No NTLMSSP signature found in {Length} bytes: {Hex}",
                credSspNeg.Length,
                Convert.ToHexString(credSspNeg, 0, Math.Min(128, credSspNeg.Length))
            );
            throw new InvalidOperationException("No NTLMSSP signature in CredSSP NEGOTIATE");
        }

        int clientVersion = CredSspMessageParser.ExtractVersion(credSspNeg);
        int negotiatedVersion = Math.Min(clientVersion, 6);
        _logger.LogDebug(
            "NTLM Type 1 at offset {Offset}, spnego={Spnego}, CredSSP clientVersion={ClientVersion}, negotiated={Negotiated}",
            negOffset,
            spnego,
            clientVersion,
            negotiatedVersion
        );

        // Echo the client's negotiate flags (at NTLMSSP signature + 12) into the CHALLENGE.
        uint clientNegotiateFlags =
            credSspNeg.Length >= negOffset + 16
                ? BitConverter.ToUInt32(credSspNeg, negOffset + 12)
                : 0;

        // Build NTLM CHALLENGE (Type 2), wrapped in SPNEGO if the client used it.
        byte[] serverChallenge = RandomNumberGenerator.GetBytes(8);
        byte[] type2Message = NtlmType2Builder.Build(serverChallenge, clientNegotiateFlags);
        byte[] credSspChallenge = spnego
            ? CredSspMessageBuilder.WrapNtlmToken(
                BuildSpnegoChallenge(type2Message),
                negotiatedVersion
            )
            : CredSspMessageBuilder.WrapNtlmToken(type2Message, negotiatedVersion);
        _logger.LogDebug(
            "Sending CredSSP CHALLENGE ({Mode}): {Length} bytes",
            spnego ? "SPNEGO" : "NTLM",
            credSspChallenge.Length
        );
        await clientSsl.WriteAsync(credSspChallenge, cancellationToken);

        // Read the AUTHENTICATE leg carrying the NTLM Type 3.
        _logger.LogDebug("Waiting for client NTLM Type 3 (AUTHENTICATE)...");
        byte[] credSspAuth = await X224Handler.ReadAvailableAsync(clientSsl, cancellationToken);
        _logger.LogDebug("Received CredSSP AUTHENTICATE: {Length} bytes", credSspAuth.Length);

        int authOffset = NtlmType3Parser.FindNtlmssp(credSspAuth);
        if (authOffset < 0)
        {
            _logger.LogWarning(
                "No NTLMSSP signature in AUTHENTICATE ({Length} bytes)",
                credSspAuth.Length
            );
            throw new InvalidOperationException("No NTLMSSP signature in CredSSP AUTHENTICATE");
        }

        ClientAuthResult authResult = NtlmType3Parser.Parse(credSspAuth, authOffset);
        authResult.CredSspVersion = negotiatedVersion;

        // In SPNEGO the Type 3 arrives alone (no pubKeyAuth yet). Complete the SPNEGO
        // exchange with an accept-completed token; the client then sends the pubKeyAuth
        // in the next leg. In bare NTLM the pubKeyAuth is already in this same message.
        byte[] pubKeyAuthMessage;
        if (spnego)
        {
            byte[] acceptCompleted = CredSspMessageBuilder.WrapNtlmToken(
                BuildSpnegoAcceptCompleted(),
                negotiatedVersion
            );
            await clientSsl.WriteAsync(acceptCompleted, cancellationToken);
            _logger.LogDebug("Sent SPNEGO accept-completed, waiting for pubKeyAuth...");
            pubKeyAuthMessage = await X224Handler.ReadAvailableAsync(clientSsl, cancellationToken);
            _logger.LogDebug("Received pubKeyAuth leg: {Length} bytes", pubKeyAuthMessage.Length);
        }
        else
        {
            pubKeyAuthMessage = credSspAuth;
        }

        authResult.ClientNonce = CredSspMessageParser.ExtractNonce(pubKeyAuthMessage);
        authResult.RawCredSspAuth = pubKeyAuthMessage;

        _logger.LogInformation("CredSSP client authenticated as: {Username}", authResult.Username);

        return authResult;
    }

    /// <summary>Detects the SPNEGO OID (1.3.6.1.5.5.2) in a raw token buffer.</summary>
    private static bool ContainsSpnegoOid(byte[] data)
    {
        byte[] oid = { 0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02 };
        for (int i = 0; i + oid.Length <= data.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < oid.Length; j++)
            {
                if (data[i + j] != oid[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Wraps an NTLM Type 2 challenge in an SPNEGO NegTokenResp:
    /// [1] { negState=accept-incomplete(1), supportedMech=NTLM-OID, responseToken=&lt;type2&gt; }.
    /// </summary>
    private static byte[] BuildSpnegoChallenge(byte[] type2)
    {
        // NTLMSSP mech OID 1.3.6.1.4.1.311.2.2.10
        byte[] ntlmOid = { 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A };
        byte[] negState = Asn1Helper.Wrap(0xA0, Asn1Helper.Wrap(0x0A, new byte[] { 0x01 }));
        byte[] supportedMech = Asn1Helper.Wrap(0xA1, Asn1Helper.Wrap(0x06, ntlmOid));
        byte[] responseToken = Asn1Helper.Wrap(0xA2, Asn1Helper.Wrap(0x04, type2));
        byte[] inner = Asn1Helper.Wrap(
            0x30,
            Asn1Helper.Concat(Asn1Helper.Concat(negState, supportedMech), responseToken)
        );
        return Asn1Helper.Wrap(0xA1, inner);
    }

    /// <summary>SPNEGO NegTokenResp with negState=accept-completed(0) and no mechListMIC.</summary>
    private static byte[] BuildSpnegoAcceptCompleted()
    {
        byte[] negState = Asn1Helper.Wrap(0xA0, Asn1Helper.Wrap(0x0A, new byte[] { 0x00 }));
        return Asn1Helper.Wrap(0xA1, Asn1Helper.Wrap(0x30, negState));
    }

    public bool DeriveSessionKey(ClientAuthResult authResult, byte[] ntHash)
    {
        _logger.LogDebug(
            "DeriveSessionKey: username={Username}, domain={Domain}",
            authResult.Username,
            authResult.Domain
        );

        byte[] ntv2Hash = NtlmCrypto.ComputeNtv2Hash(
            ntHash,
            authResult.Username,
            authResult.Domain
        );
        byte[] sessionBaseKey = NtlmCrypto.ComputeSessionBaseKey(ntv2Hash, authResult.NtProofStr);

        if (
            authResult.EncryptedRandomSessionKey != null
            && authResult.EncryptedRandomSessionKey.Length == 16
        )
        {
            authResult.ExportedSessionKey = NtlmCrypto.DecryptExportedSessionKey(
                sessionBaseKey,
                authResult.EncryptedRandomSessionKey
            );
        }
        else
        {
            authResult.ExportedSessionKey = sessionBaseKey;
        }

        return true;
    }

    public bool VerifyClientPubKeyAuth(
        ClientAuthResult authResult,
        byte[] credSspAuth,
        X509Certificate2 certificate
    )
    {
        byte[] subjectPublicKey = Asn1Helper.ExtractSubjectPublicKey(
            certificate.PublicKey.ExportSubjectPublicKeyInfo()
        );

        byte[]? clientPubKeyAuth = CredSspMessageParser.ExtractPubKeyAuth(credSspAuth, 0);
        if (clientPubKeyAuth == null)
        {
            _logger.LogWarning("No pubKeyAuth in client TSRequest");
            return false;
        }

        byte[] decrypted = NtlmCrypto.Unseal(
            authResult.ExportedSessionKey,
            clientPubKeyAuth,
            clientToServer: true
        );

        bool match;
        if (authResult.CredSspVersion >= 5)
        {
            byte[] expectedHash = NtlmCrypto.ComputeClientServerHash(
                authResult.ClientNonce ?? Array.Empty<byte>(),
                subjectPublicKey
            );
            match = decrypted.SequenceEqual(expectedHash);
        }
        else
        {
            match = decrypted.SequenceEqual(subjectPublicKey);
        }

        _logger.LogDebug(
            "pubKeyAuth verification (v{Version}): {Match}",
            authResult.CredSspVersion,
            match
        );
        if (!match)
        {
            _logger.LogWarning(
                "pubKeyAuth mismatch. ExpectedLen={ExpectedLen}",
                authResult.CredSspVersion >= 5 ? 32 : subjectPublicKey.Length
            );
        }

        return match;
    }

    public async Task SendPubKeyResponseAsync(
        SslStream clientSsl,
        ClientAuthResult authResult,
        X509Certificate2 certificate,
        CancellationToken cancellationToken
    )
    {
        byte[] subjectPublicKey = Asn1Helper.ExtractSubjectPublicKey(
            certificate.PublicKey.ExportSubjectPublicKeyInfo()
        );

        byte[] dataToSeal;
        if (authResult.CredSspVersion >= 5)
        {
            dataToSeal = NtlmCrypto.ComputeServerClientHash(
                authResult.ClientNonce ?? Array.Empty<byte>(),
                subjectPublicKey
            );
        }
        else
        {
            dataToSeal = (byte[])subjectPublicKey.Clone();
            dataToSeal[0] = (byte)(dataToSeal[0] + 1);
        }

        byte[] sealedData = NtlmCrypto.Seal(
            authResult.ExportedSessionKey,
            dataToSeal,
            serverToClient: true
        );

        byte[] response = CredSspMessageBuilder.BuildPubKeyResponse(
            sealedData,
            authResult.ClientNonce,
            authResult.CredSspVersion
        );
        await clientSsl.WriteAsync(response, cancellationToken);
    }

    public async Task ReadTsCredentialsAsync(
        SslStream clientSsl,
        CancellationToken cancellationToken
    )
    {
        using CancellationTokenSource credentialsCts = RdpTimeouts.CreateLinked(
            cancellationToken,
            RdpTimeouts.Ntlm
        );
        await X224Handler.ReadAvailableAsync(clientSsl, credentialsCts.Token);
    }
}
