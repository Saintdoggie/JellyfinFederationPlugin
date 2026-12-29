using System;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Federation.Services.Pairing;

/// <summary>Version two uses the platform ML-KEM provider for setup. The QUIC transport is separate.</summary>
internal static class HybridPairing
{
    internal const int Version = 2;
    private const string Prefix = "JFP2.";
    private const int CheckLength = 16;
    private static readonly byte[] Context = Encoding.ASCII.GetBytes("jf-fed-pair/2 P256 ML-KEM-768");
    internal static MLKemAlgorithm Algorithm => MLKemAlgorithm.MLKem768;

    internal static string? Unavailable => !OperatingSystem.IsLinux()
        ? "Pairing needs Linux on both servers in this beta."
        : !MLKem.IsSupported ? "Pairing needs ML-KEM support in .NET 10 and OpenSSL 3.5 or newer." : null;

    // Encode a bounded envelope around the existing endpoint/expiry/certificate
    // format. The checksum only detects copy errors. The two administrators
    // still authenticate the complete exchange by comparing the safety number.
    internal sealed record Envelope(byte[] Frame, byte[] Material, string Inner)
    {
        internal string Text => Prefix + Base64Url.EncodeToString(Frame);
        internal byte[] Id => PairingCode.HashOffer(Frame);
    }

    private static int Size(PairingCodeKind kind) => kind == PairingCodeKind.Offer
        ? Algorithm.EncapsulationKeySizeInBytes : Algorithm.CiphertextSizeInBytes;

    internal static Envelope Encode(PairingCode code, byte[] material, byte[]? offerSecret = null)
    {
        if (material.Length != Size(code.Kind)) throw new CryptographicException("Invalid pairing material.");
        var (inner, text) = code.Encode(offerSecret);
        var payload = PairingCrypto.Concat([Version, (byte)code.Kind], material, inner);
        return new Envelope(PairingCrypto.Concat(payload, SHA256.HashData(payload)[..CheckLength]), material, text);
    }

    internal static Envelope? Read(string? text, PairingCodeKind kind)
    {
        if (text == null || text.Length > 2000 || !text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var encoded = text.AsSpan(Prefix.Length);
        if (!Base64Url.IsValid(encoded)) return null;
        var frame = Base64Url.DecodeFromChars(encoded);
        var offset = 2 + Size(kind);
        if (frame.Length <= offset + CheckLength || frame[0] != Version || frame[1] != (byte)kind
            || !SHA256.HashData(frame.AsSpan(0, frame.Length - CheckLength)).AsSpan(0, CheckLength).SequenceEqual(frame.AsSpan(^CheckLength))
            || !encoded.SequenceEqual(Base64Url.EncodeToString(frame))) return null;

        return new Envelope(frame, frame[2..offset], Base32.Encode(frame[offset..^CheckLength]));
    }

    // Bind both public keys, both certificates, both endpoint lists and the
    // ciphertext in order. The KEM shared secret and EC secret never travel in
    // either code. Both are mandatory, with no negotiation or legacy fallback.
    internal static (byte[] Key, string Safety) Finish(ECDiffieHellman own, PairingCode offer, PairingCode answer,
        byte[] offerFrame, byte[] answerFrame, byte[] kemSecret, bool answering)
    {
        byte[]? classical = null;
        byte[]? combined = null;
        try
        {
            if (kemSecret.Length != Algorithm.SharedSecretSizeInBytes) throw new CryptographicException("Invalid shared secret size.");
            var transcript = SHA256.HashData(PairingCrypto.Concat(Context, SHA256.HashData(offerFrame), SHA256.HashData(answerFrame)));
            classical = PairingCrypto.DerivePairKey(own, answering ? offer.PublicKey : answer.PublicKey,
                offer.Secret, answer.Secret, answer.OfferHash, offer.CertificateFingerprint, answer.CertificateFingerprint);
            combined = PairingCrypto.Concat(classical, kemSecret);
            var safety = PairingCrypto.SafetyNumber(transcript, offer.CertificateFingerprint, answer.CertificateFingerprint,
                offer.PublicKey, answer.PublicKey);
            return (HKDF.DeriveKey(HashAlgorithmName.SHA256, combined, PairingCrypto.KeyLength, transcript, Context), safety);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kemSecret);
            if (classical != null) CryptographicOperations.ZeroMemory(classical);
            if (combined != null) CryptographicOperations.ZeroMemory(combined);
        }
    }
}
