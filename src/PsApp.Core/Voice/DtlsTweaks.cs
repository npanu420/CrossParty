using System.Reflection;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using SIPSorcery.Net;
using SIPSorcery.Net.SharpSRTP.DTLSSRTP;

namespace PsApp.Core.Voice;

/// <summary>
/// Tweaks to SIPSorcery's DTLS that its configuration does not expose.
/// Sony's voice bridge (an older Jitsi Videobridge) asks for a client certificate signed with a hash that SIPSorcery,
/// hardwired to SHA-256, does not offer, so the same certificate is presented again with a different hash.
/// </summary>
public static class DtlsTweaks
{
    public const short HashSha1 = 2;
    public const short HashSha256 = 4;
    public const short SignatureRsa = 1;
    public const short SignatureEcdsa = 3;

    /// <summary>
    /// Replaces the local certificate with a fresh ECDSA one (and updates the fingerprint advertised in the SDP).
    /// Call it right after creating the peer connection with <c>X_UseRsaForDtlsCertificate = true</c>:
    /// the ClientHello still offers the RSA cipher suites (the server certificate is RSA) while the
    /// client certificate is ECDSA, as browsers do. Then, after setRemoteDescription, call
    /// <see cref="SetClientCertificateHash"/> with an ECDSA signature.
    /// </summary>
    public static bool UseEcdsaClientCertificate(RTCPeerConnection pc)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        var t = typeof(RTCPeerConnection);
        var crypto = t.GetField("_crypto", F)?.GetValue(pc);
        var utils = t.Assembly.GetType("SIPSorcery.Net.DtlsUtils");
        var create = utils?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == "CreateSelfSignedTlsCert" && m.GetParameters().Length == 2);
        var fingerprint = utils?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == "Fingerprint" && m.GetParameters().Length == 1
                                 && m.GetParameters()[0].ParameterType.Name == "Certificate");
        if (crypto is null || create is null || fingerprint is null) return false;

        var pair = create.Invoke(null, [crypto, false])!;
        var cert = pair.GetType().GetField("Item1")!.GetValue(pair);
        var key = pair.GetType().GetField("Item2")!.GetValue(pair);
        t.GetField("_dtlsCertificate", F)!.SetValue(pc, cert);
        t.GetField("_dtlsPrivateKey", F)!.SetValue(pc, key);
        t.GetProperty("DtlsCertificateFingerprint")!.SetValue(pc, fingerprint.Invoke(null, [cert]));
        return true;
    }

    /// <summary>
    /// Call after setRemoteDescription (the DTLS transport already exists) and before ICE connects.
    /// Returns false if SIPSorcery's internals do not look as expected.
    /// </summary>
    public static bool SetClientCertificateHash(RTCPeerConnection pc, short hashAlgorithm, short signatureAlgorithm = SignatureRsa)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        var handle = typeof(RTCPeerConnection).GetField("_dtlsHandle", F)?.GetValue(pc);
        var cert = typeof(RTCPeerConnection).GetField("_dtlsCertificate", F)?.GetValue(pc);
        var key = typeof(RTCPeerConnection).GetField("_dtlsPrivateKey", F)?.GetValue(pc);
        var peer = handle?.GetType().GetField("_connection", F)?.GetValue(handle);
        var set = peer?.GetType().GetMethod("SetCertificate", BindingFlags.Instance | BindingFlags.Public);
        if (peer is null || set is null || cert is null || key is null) return false;
        set.Invoke(peer, [cert, key, signatureAlgorithm, hashAlgorithm]);
        return true;
    }

    /// <summary>
    /// Replaces the DTLS client created by SIPSorcery with <see cref="MixedDtlsSrtpClient"/>: it offers both RSA and ECDSA cipher
    /// suites and signs with the local ECDSA certificate (see <see cref="UseEcdsaClientCertificate"/>).
    /// Call after setRemoteDescription and before ICE connects.
    /// </summary>
    public static bool UseMixedClient(RTCPeerConnection pc)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        var t = typeof(RTCPeerConnection);
        var handle = t.GetField("_dtlsHandle", F)?.GetValue(pc);
        var crypto = t.GetField("_crypto", F)?.GetValue(pc) as TlsCrypto;
        var cert = t.GetField("_dtlsCertificate", F)?.GetValue(pc) as Certificate;
        var key = t.GetField("_dtlsPrivateKey", F)?.GetValue(pc) as AsymmetricKeyParameter;
        var connField = handle?.GetType().GetField("_connection", F);
        if (handle is null || crypto is null || cert is null || key is null || connField is null) return false;
        if (connField.GetValue(handle) is not DtlsSrtpClient) return false; // we are the DTLS server: nothing to do

        var client = new MixedDtlsSrtpClient(crypto, cert, key) { ForceUseExtendedMasterSecret = true };
        connField.SetValue(handle, client);
        Hook(handle, client, "OnSessionStarted", "DtlsSrtpTransport_OnSessionStarted");
        Hook(handle, client, "OnAlert", "DtlsSrtpTransport_OnAlert");
        return true;
    }

    private static void Hook(object transport, object client, string eventName, string handlerName)
    {
        var ev = client.GetType().GetEvent(eventName, BindingFlags.Instance | BindingFlags.Public)
                 ?? throw new MissingMemberException(client.GetType().Name, eventName);
        var handler = transport.GetType().GetMethod(handlerName, BindingFlags.Instance | BindingFlags.NonPublic)
                      ?? throw new MissingMethodException(transport.GetType().Name, handlerName);
        ev.AddEventHandler(client, Delegate.CreateDelegate(ev.EventHandlerType!, transport, handler));
    }
}

/// <summary>DTLS-SRTP client that offers RSA and ECDSA cipher suites and signs with an ECDSA certificate.</summary>
public sealed class MixedDtlsSrtpClient(TlsCrypto crypto, Certificate cert, AsymmetricKeyParameter key)
    : DtlsSrtpClient(crypto, cert, key, DtlsTweaks.SignatureEcdsa, DtlsTweaks.HashSha256)
{
    protected override int[] GetSupportedCipherSuites() =>
    [
        CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
        CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
        CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
        CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
        CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA256,
        CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA256,
        CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA,
        CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA,
    ];
}
