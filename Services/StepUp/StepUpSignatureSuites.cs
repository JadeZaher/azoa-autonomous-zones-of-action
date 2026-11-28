// SPDX-License-Identifier: UNLICENSED

extern alias BCCrypto2;

using System.Numerics;
using System.Security.Cryptography;
using BCCrypto2::Org.BouncyCastle.Asn1.Nist;
using BCCrypto2::Org.BouncyCastle.Crypto.Parameters;
using BCCrypto2::Org.BouncyCastle.Crypto.Signers;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>One signature suite of the hybrid approval policy.</summary>
public interface IStepUpSignatureSuite
{
    /// <summary>Exact suite name, e.g. <c>ES256</c>.</summary>
    string Algorithm { get; }

    /// <summary>True when <paramref name="publicKey"/> has an acceptable encoding for this suite.</summary>
    bool IsValidPublicKey(byte[] publicKey);

    /// <summary>Verifies; malformed input is an invalid signature, never an exception.</summary>
    bool Verify(byte[] signature, byte[] message, byte[] publicKey);
}

/// <summary>ECDSA P-256 / SHA-256, raw 64-byte r||s, low-S only (matches noble's default verify).</summary>
public sealed class Es256Suite : IStepUpSignatureSuite
{
    private const int CompressedLength = 33;
    private const int UncompressedLength = 65;
    private const int SignatureLength = 64;

    private static readonly BigInteger Order = BigInteger.Parse(
        "0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551",
        System.Globalization.NumberStyles.HexNumber);

    private static readonly BigInteger HalfOrder = Order >> 1;

    /// <inheritdoc/>
    public string Algorithm => StepUpAlgorithms.Es256;

    /// <inheritdoc/>
    public bool IsValidPublicKey(byte[] publicKey) => TryDecode(publicKey, out _);

    /// <inheritdoc/>
    public bool Verify(byte[] signature, byte[] message, byte[] publicKey)
    {
        if (signature.Length != SignatureLength || !TryDecode(publicKey, out var point)) return false;
        var r = new BigInteger(signature.AsSpan(0, 32), isUnsigned: true, isBigEndian: true);
        var s = new BigInteger(signature.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
        if (r.IsZero || s.IsZero || r >= Order || s > HalfOrder) return false;
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = point });
        return key.VerifyData(message, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static bool TryDecode(byte[] encoded, out ECPoint point)
    {
        point = default;
        if (encoded.Length is not (CompressedLength or UncompressedLength)) return false;
        try
        {
            // DecodePoint validates the point is on the curve (and decompresses a 33-byte key).
            var decoded = NistNamedCurves.GetByName("P-256").Curve.DecodePoint(encoded).Normalize();
            if (decoded.IsInfinity) return false;
            point = new ECPoint { X = decoded.AffineXCoord.GetEncoded(), Y = decoded.AffineYCoord.GetEncoded() };
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>ML-DSA-65 (FIPS 204), pure mode, empty context; 1952-byte key, 3309-byte signature.</summary>
public sealed class MlDsa65Suite : IStepUpSignatureSuite
{
    private const int PublicKeyLength = 1952;
    private const int SignatureLength = 3309;

    /// <inheritdoc/>
    public string Algorithm => StepUpAlgorithms.MlDsa65;

    /// <inheritdoc/>
    public bool IsValidPublicKey(byte[] publicKey) => publicKey.Length == PublicKeyLength;

    /// <inheritdoc/>
    public bool Verify(byte[] signature, byte[] message, byte[] publicKey)
    {
        if (signature.Length != SignatureLength || publicKey.Length != PublicKeyLength) return false;
        var key = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, publicKey);
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, false);
        signer.Init(false, key);
        signer.BlockUpdate(message, 0, message.Length);
        return signer.VerifySignature(signature);
    }
}
