extern alias BCCrypto2;
using System.Numerics;
using System.Security.Cryptography;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Providers.Blockchain.Ethereum;
using BCCrypto2::Org.BouncyCastle.Asn1.Nist;
using Nethereum.Signer;
using Solnet.Wallet;
using Ed25519Signer = BCCrypto2::Org.BouncyCastle.Crypto.Signers.Ed25519Signer;
using Ed25519PublicKeyParameters = BCCrypto2::Org.BouncyCastle.Crypto.Parameters.Ed25519PublicKeyParameters;

namespace AZOA.WebAPI.Services.Signing;

/// <inheritdoc/>
public sealed class WalletSignatureVerifier : IWalletSignatureVerifier
{
    private static readonly BigInteger Secp256k1Order = new(Convert.FromHexString("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141"), true, true);
    private static readonly BigInteger P256Order = new(Convert.FromHexString("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551"), true, true);

    /// <inheritdoc/>
    public bool Verify(string chainType, string address, byte[] message, byte[] signature)
    {
        if (message is not { Length: > 0 } || signature is null
            || !WalletAuthIdentity.TryCreate(address, chainType, out var canonical, out var chain)) return false;
        if (chain == "ethereum") return VerifyEthereum(canonical, message, signature);
        if (chain == "p256") return VerifyP256(canonical, message, signature);
        if (signature.Length != 64) return false;
        var publicKey = chain switch
        {
            "algorand" => new Algorand.Address(canonical).Bytes,
            "ed25519" => Convert.FromHexString(canonical),
            _ => new PublicKey(canonical).KeyBytes,
        };
        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch (ArgumentException) { return false; }
    }

    private static bool VerifyP256(string compressedHex, byte[] message, byte[] signature)
    {
        if (signature.Length != 64) return false;
        var r = new BigInteger(signature.AsSpan(0, 32), isUnsigned: true, isBigEndian: true);
        var s = new BigInteger(signature.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
        if (r <= 0 || r >= P256Order || s <= 0 || s > P256Order / 2) return false;
        try
        {
            var decoded = NistNamedCurves.GetByName("P-256").Curve.DecodePoint(Convert.FromHexString(compressedHex)).Normalize();
            if (decoded.IsInfinity) return false;
            var point = new ECPoint { X = decoded.AffineXCoord.GetEncoded(), Y = decoded.AffineYCoord.GetEncoded() };
            using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = point });
            return key.VerifyData(message, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (ArgumentException) { return false; }
        catch (CryptographicException) { return false; }
    }

    private static bool VerifyEthereum(string address, byte[] message, byte[] signature)
    {
        if (signature.Length != 65 || signature[64] is not (0 or 1 or 27 or 28)) return false;
        var r = new BigInteger(signature.AsSpan(0, 32), true, true);
        var s = new BigInteger(signature.AsSpan(32, 32), true, true);
        if (r <= 0 || r >= Secp256k1Order || s <= 0 || s > Secp256k1Order / 2) return false;
        var normalized = signature.ToArray();
        if (normalized[64] < 27) normalized[64] += 27;
        try
        {
            var recovered = new EthereumMessageSigner().EcRecover(message, "0x" + Convert.ToHexString(normalized));
            return EthereumAddress.AreSame(address, recovered);
        }
        catch (ArgumentException) { return false; }
        catch (ArithmeticException) { return false; }
    }
}
