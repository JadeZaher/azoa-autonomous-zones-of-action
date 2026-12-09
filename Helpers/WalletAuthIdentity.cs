extern alias BCCrypto2;

using System.Buffers.Text;
using System.Numerics;
using AZOA.WebAPI.Providers.Blockchain.Ethereum;
using BCCrypto2::Org.BouncyCastle.Asn1.Nist;
using Solnet.Wallet;

namespace AZOA.WebAPI.Helpers;

/// <summary>Canonical chain-aware identity used by wallet authentication and unique bindings.</summary>
public static class WalletAuthIdentity
{
    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private const string DidKeyPrefix = "did:key:z";

    public static bool TryCreate(string? address, string? chainType, out string canonicalAddress, out string canonicalChain)
    {
        canonicalAddress = string.Empty;
        canonicalChain = chainType?.Trim().ToLowerInvariant() ?? string.Empty;
        var value = address?.Trim() ?? string.Empty;
        switch (canonicalChain)
        {
            case "ethereum":
                if (!EthereumAddress.TryParse(value, out var parsed) || parsed == EthereumAddress.Zero) return false;
                canonicalAddress = parsed.ToLowerInvariant();
                return true;
            case "algorand":
                if (!Algorand.Address.IsValid(value)) return false;
                canonicalAddress = new Algorand.Address(value).ToString();
                return true;
            case "solana":
                try
                {
                    var key = new PublicKey(value);
                    if (key.KeyBytes.Length != 32 || key.Key != value) return false;
                    canonicalAddress = key.Key;
                    return true;
                }
                catch (ArgumentException) { return false; }
                catch (FormatException) { return false; }
            case "did:key":
                return TryParseDidKey(value, out canonicalAddress, out canonicalChain);
            case "ed25519":
                if (value.StartsWith(DidKeyPrefix, StringComparison.Ordinal))
                {
                    if (!TryParseDidKey(value, out var didAddr, out var didChain) || didChain != "ed25519") return false;
                    canonicalAddress = didAddr;
                    return true;
                }
                if (!TryDecodePublicKeyBytes(value, out var edBytes) || edBytes.Length != 32 || AllZero(edBytes)) return false;
                canonicalAddress = Convert.ToHexStringLower(edBytes);
                return true;
            case "p256":
            case "es256":
            case "p-256":
                canonicalChain = "p256";
                if (value.StartsWith(DidKeyPrefix, StringComparison.Ordinal))
                {
                    if (!TryParseDidKey(value, out var didP256, out var didP256Chain) || didP256Chain != "p256") return false;
                    canonicalAddress = didP256;
                    return true;
                }
                return TryDecodePublicKeyBytes(value, out var p256Bytes) && TryCompressP256Point(p256Bytes, out canonicalAddress);
            default:
                return false;
        }
    }

    private static bool TryParseDidKey(string did, out string canonicalAddress, out string canonicalChain)
    {
        canonicalAddress = string.Empty;
        canonicalChain = string.Empty;
        if (!did.StartsWith(DidKeyPrefix, StringComparison.Ordinal) || !TryBase58Decode(did[DidKeyPrefix.Length..], out var decoded))
            return false;

        // Multicodec 0xed01 = Ed25519 public key (2-byte varint + 32-byte raw key)
        if (decoded.Length == 34 && decoded[0] == 0xed && decoded[1] == 0x01)
        {
            var key = decoded.AsSpan(2);
            if (AllZero(key)) return false;
            canonicalChain = "ed25519";
            canonicalAddress = Convert.ToHexStringLower(key);
            return true;
        }

        // Multicodec 0x1200 (unsigned varint [0x80, 0x24]) = P-256 compressed SEC1 public key (2-byte varint + 33-byte key)
        if (decoded.Length == 35 && decoded[0] == 0x80 && decoded[1] == 0x24
            && TryCompressP256Point(decoded.AsSpan(2).ToArray(), out var compressedHex))
        {
            canonicalChain = "p256";
            canonicalAddress = compressedHex;
            return true;
        }

        return false;
    }

    private static bool TryCompressP256Point(byte[] encoded, out string compressedHex)
    {
        compressedHex = string.Empty;
        if (encoded.Length is not (33 or 65)) return false;
        try
        {
            var point = NistNamedCurves.GetByName("P-256").Curve.DecodePoint(encoded).Normalize();
            if (point.IsInfinity) return false;
            compressedHex = Convert.ToHexStringLower(point.GetEncoded(true));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryDecodePublicKeyBytes(string value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || ((value.Length is 64 or 66 or 130) && ByteEncoding.IsHex(value)))
        {
            var hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
            if (!ByteEncoding.IsHex(hex)) return false;
            bytes = Convert.FromHexString(hex);
            return true;
        }
        if (Base64Url.IsValid(value) && (value.Contains('-') || value.Contains('_') || value.Length % 4 != 0))
        {
            bytes = Base64Url.DecodeFromChars(value);
            return true;
        }
        try
        {
            bytes = Convert.FromBase64String(value);
            return true;
        }
        catch (FormatException)
        {
            if (!Base64Url.IsValid(value)) return false;
            bytes = Base64Url.DecodeFromChars(value);
            return true;
        }
    }

    private static bool TryBase58Decode(string input, out byte[] output)
    {
        output = [];
        if (string.IsNullOrEmpty(input) || input.Length > 256) return false;
        var leadingZeros = 0;
        while (leadingZeros < input.Length && input[leadingZeros] == '1') leadingZeros++;

        var acc = BigInteger.Zero;
        foreach (var ch in input)
        {
            var digit = Base58Alphabet.IndexOf(ch);
            if (digit < 0) return false;
            acc = (acc * 58) + digit;
        }

        var tail = acc.IsZero ? [] : acc.ToByteArray(isUnsigned: true, isBigEndian: true);
        output = new byte[leadingZeros + tail.Length];
        tail.CopyTo(output, leadingZeros);
        return true;
    }

    private static bool AllZero(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            if (b != 0) return false;
        return true;
    }
}
