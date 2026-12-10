using System.Buffers.Text;
using System.Numerics;
using System.Security.Cryptography;
using AZOA.WebAPI.Helpers;
using AZOA.WebAPI.Services.Signing;
using FluentAssertions;
using Nethereum.Signer;
using Solnet.Wallet;
using Xunit;

namespace AZOA.WebAPI.Tests.Core;

public sealed class WalletSignatureVerifierTests
{
    [Fact]
    public void Ethereum_personal_sign_uses_exact_UTF8_bytes_and_rejects_other_authorities()
    {
        var signer = EthECKey.GenerateKey();
        var other = EthECKey.GenerateKey();
        var message = System.Text.Encoding.UTF8.GetBytes("AZOA-AUTH-v1\nissuer:azoa\nnonce:unicode-\u00e9");
        var signature = Convert.FromHexString(new EthereumMessageSigner().Sign(message, signer)[2..]);
        var verifier = new WalletSignatureVerifier();
        verifier.Verify("Ethereum", signer.GetPublicAddress(), message, signature).Should().BeTrue();
        verifier.Verify("ethereum", signer.GetPublicAddress().ToLowerInvariant(), message, signature).Should().BeTrue();
        verifier.Verify("ethereum", other.GetPublicAddress(), message, signature).Should().BeFalse();
        verifier.Verify("ethereum", signer.GetPublicAddress(), [..message, 10], signature).Should().BeFalse();
        verifier.Verify("solana", signer.GetPublicAddress(), message, signature).Should().BeFalse();
        signature[64] = 35;
        verifier.Verify("ethereum", signer.GetPublicAddress(), message, signature).Should().BeFalse();
    }

    [Fact]
    public void Solana_signs_raw_message_and_preserves_address_case()
    {
        var account = new Account();
        var message = System.Text.Encoding.UTF8.GetBytes("AZOA-AUTH-v1\nissuer:azoa\nchain:solana\nnonce:one");
        var signature = account.Sign(message);
        var verifier = new WalletSignatureVerifier();
        verifier.Verify("solana", account.PublicKey.Key, message, signature).Should().BeTrue();
        verifier.Verify("solana", account.PublicKey.Key, [..message, 0], signature).Should().BeFalse();
        verifier.Verify("algorand", account.PublicKey.Key, message, signature).Should().BeFalse();
        WalletAuthIdentity.TryCreate(account.PublicKey.Key, "SOLANA", out var normalized, out var chain).Should().BeTrue();
        normalized.Should().Be(account.PublicKey.Key);
        chain.Should().Be("solana");
    }

    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    public void Signature_hex_is_not_misread_as_base64(int size)
    {
        var original = Enumerable.Repeat((byte)0xab, size).ToArray();
        AZOA.WebAPI.Helpers.ByteEncoding.TryDecodeSignature(Convert.ToHexString(original), out var bare).Should().BeTrue();
        AZOA.WebAPI.Helpers.ByteEncoding.TryDecodeSignature("0x" + Convert.ToHexString(original), out var prefixed).Should().BeTrue();
        AZOA.WebAPI.Helpers.ByteEncoding.TryDecodeSignature(Convert.ToBase64String(original), out var encoded).Should().BeTrue();
        bare.Should().Equal(original);
        prefixed.Should().Equal(original);
        encoded.Should().Equal(original);
    }

    [Fact]
    public void DidKey_Ed25519_And_RawEd25519_CanonicalizeToSameIdentity_AndVerify()
    {
        var account = new Account();
        var pub32 = account.PublicKey.KeyBytes;
        var didKey = "did:key:z" + Base58Encode([0xed, 0x01, .. pub32]);
        var message = System.Text.Encoding.UTF8.GetBytes("AZOA-OIDC-WALLET-v1|req-123|azoa_client_1");
        var signature = account.Sign(message);

        WalletAuthIdentity.TryCreate(didKey, "did:key", out var didAddr, out var didChain).Should().BeTrue();
        WalletAuthIdentity.TryCreate(Base64Url.EncodeToString(pub32), "ed25519", out var b64Addr, out var b64Chain).Should().BeTrue();
        didChain.Should().Be("ed25519");
        b64Chain.Should().Be("ed25519");
        didAddr.Should().Be(b64Addr, "did:key:z6Mk... and raw Ed25519 bytes represent the exact same cryptographic identity");

        var verifier = new WalletSignatureVerifier();
        verifier.Verify("did:key", didKey, message, signature).Should().BeTrue();
        verifier.Verify("ed25519", didKey, message, signature).Should().BeTrue();
        verifier.Verify("ed25519", Convert.ToHexString(pub32), message, signature).Should().BeTrue();
        verifier.Verify("ed25519", didKey, [.. message, (byte)'!'], signature).Should().BeFalse();
    }

    [Fact]
    public void P256_Es256_VerifiesLowSSignatures_RejectsHighS_AndUnifiesUncompressedCompressedAndDidKey()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = ecdsa.ExportParameters(false).Q;
        byte[] uncompressed = [0x04, .. q.X!, .. q.Y!];
        byte[] compressed = [(byte)(q.Y![^1] % 2 == 0 ? 0x02 : 0x03), .. q.X!];
        var didKeyP256 = "did:key:z" + Base58Encode([0x80, 0x24, .. compressed]);

        WalletAuthIdentity.TryCreate(Base64Url.EncodeToString(uncompressed), "es256", out var fromUncompressed, out var chainA).Should().BeTrue();
        WalletAuthIdentity.TryCreate(Convert.ToHexString(compressed), "p256", out var fromCompressed, out var chainB).Should().BeTrue();
        WalletAuthIdentity.TryCreate(didKeyP256, "did:key", out var fromDidKey, out var chainC).Should().BeTrue();
        chainA.Should().Be("p256");
        chainB.Should().Be("p256");
        chainC.Should().Be("p256");
        fromUncompressed.Should().Be(fromCompressed).And.Be(fromDidKey);

        var order = new BigInteger(Convert.FromHexString("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551"), true, true);
        var message = System.Text.Encoding.UTF8.GetBytes("AZOA-OIDC-WALLET-v1|req-456|azoa_neos");
        var rawSig = ecdsa.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var s = new BigInteger(rawSig.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
        var lowS = s <= order / 2 ? s : order - s;
        var highS = order - lowS;

        var lowSig = WithS(rawSig, lowS);
        var highSig = WithS(rawSig, highS);

        var verifier = new WalletSignatureVerifier();
        verifier.Verify("es256", Base64Url.EncodeToString(uncompressed), message, lowSig).Should().BeTrue();
        verifier.Verify("p256", didKeyP256, message, lowSig).Should().BeTrue();
        verifier.Verify("p256", didKeyP256, message, highSig).Should().BeFalse("high-S ECDSA signatures are malleable and must fail closed");
    }

    private static byte[] WithS(byte[] sig64, BigInteger sVal)
    {
        var copy = (byte[])sig64.Clone();
        Array.Clear(copy, 32, 32);
        var sBytes = sVal.ToByteArray(isUnsigned: true, isBigEndian: true);
        sBytes.CopyTo(copy, 64 - sBytes.Length);
        return copy;
    }

    private static string Base58Encode(byte[] data)
    {
        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        var zeros = 0;
        while (zeros < data.Length && data[zeros] == 0) zeros++;
        var num = new BigInteger(data, isUnsigned: true, isBigEndian: true);
        var chars = new Stack<char>();
        while (num > 0)
        {
            num = BigInteger.DivRem(num, 58, out var rem);
            chars.Push(alphabet[(int)rem]);
        }
        for (var i = 0; i < zeros; i++) chars.Push('1');
        return new string(chars.ToArray());
    }
}
