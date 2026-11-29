extern alias BCCrypto2;

using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BCCrypto2::Org.BouncyCastle.Crypto.Generators;
using BCCrypto2::Org.BouncyCastle.Crypto.Parameters;
using BCCrypto2::Org.BouncyCastle.Crypto.Signers;
using BCCrypto2::Org.BouncyCastle.Security;

namespace AZOA.WebAPI.IntegrationTests.StepUp;

/// <summary>
/// A phone standing in for the real authenticator: holds an ES256 and an ML-DSA-65 key and signs the exact
/// canonical-JSON bytes of an approval request (the wire contract of azoa-authenticator <c>envelope.ts</c>).
/// Its canonicaliser is written independently of the server's so the two can disagree and fail a test.
/// </summary>
public sealed class SimulatedDevice
{
    private static readonly BigInteger P256Order = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", NumberStyles.HexNumber);

    private readonly ECDsa _es256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly MLDsaPrivateKeyParameters _mlDsaPrivate;

    public SimulatedDevice()
    {
        var generator = new MLDsaKeyPairGenerator();
        generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), MLDsaParameters.ml_dsa_65));
        var pair = generator.GenerateKeyPair();
        _mlDsaPrivate = (MLDsaPrivateKeyParameters)pair.Private;
        MlDsaPublicKey = ((MLDsaPublicKeyParameters)pair.Public).GetEncoded();
    }

    public string DeviceId { get; set; } = string.Empty;

    public string DeviceToken { get; set; } = string.Empty;

    public byte[] MlDsaPublicKey { get; }

    /// <summary>SEC1 compressed P-256 point (33 bytes), the encoding noble emits by default.</summary>
    public byte[] Es256PublicKeyCompressed
    {
        get
        {
            var point = _es256.ExportParameters(false).Q;
            var compressed = new byte[33];
            compressed[0] = (byte)(point.Y![^1] % 2 == 0 ? 0x02 : 0x03);
            point.X!.CopyTo(compressed, 1);
            return compressed;
        }
    }

    /// <summary>The <c>keys</c> array of <c>POST api/stepup/devices</c>.</summary>
    public object[] EnrolmentKeys(string? mlDsaKeyId = null) =>
    [
        new { alg = "ES256", keyId = "es256-1", publicKey = Base64Url(Es256PublicKeyCompressed) },
        new { alg = "ML-DSA-65", keyId = mlDsaKeyId ?? "mldsa-1", publicKey = Base64Url(MlDsaPublicKey) },
    ];

    /// <summary>Both signatures over <paramref name="request"/> (the object <c>GET devices/{id}/approvals</c> returned).</summary>
    public object[] Sign(JsonElement request, bool es256Only = false)
    {
        var payload = Encoding.UTF8.GetBytes(Canonical(request));
        var signatures = new List<object> { new { alg = "ES256", keyId = "es256-1", sig = Base64Url(SignEs256(payload)) } };
        if (!es256Only) signatures.Add(new { alg = "ML-DSA-65", keyId = "mldsa-1", sig = Base64Url(SignMlDsa(payload)) });
        return [.. signatures];
    }

    /// <summary>P1363 <c>r||s</c> with <c>s</c> forced low, because the server must refuse high-S like noble does.</summary>
    private byte[] SignEs256(byte[] payload)
    {
        var signature = _es256.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var s = new BigInteger(signature.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
        if (s <= P256Order / 2) return signature;
        var low = (P256Order - s).ToByteArray(isUnsigned: true, isBigEndian: true);
        var result = (byte[])signature.Clone();
        Array.Clear(result, 32, 32);
        low.CopyTo(result, 64 - low.Length);
        return result;
    }

    private byte[] SignMlDsa(byte[] payload)
    {
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);   // pure mode, empty context
        signer.Init(true, _mlDsaPrivate);
        signer.BlockUpdate(payload, 0, payload.Length);
        return signer.GenerateSignature();
    }

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>canonicalJson from <c>encoding.ts</c>: keys in UTF-16 code-unit order, safe integers only, JSON.stringify escaping.</summary>
    public static string Canonical(JsonElement value)
    {
        var builder = new StringBuilder();
        Write(builder, value);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                var first = true;
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first) builder.Append(',');
                    first = false;
                    WriteString(builder, property.Name);
                    builder.Append(':');
                    Write(builder, property.Value);
                }
                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    if (index++ > 0) builder.Append(',');
                    Write(builder, item);
                }
                builder.Append(']');
                break;
            case JsonValueKind.String:
                WriteString(builder, value.GetString()!);
                break;
            case JsonValueKind.Number:
                builder.Append(value.GetInt64().ToString(CultureInfo.InvariantCulture));
                break;
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            default:
                builder.Append("null");
                break;
        }
    }

    private static void WriteString(StringBuilder builder, string text)
    {
        builder.Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                case < ' ': builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: builder.Append(c); break;
            }
        }
        builder.Append('"');
    }
}
