using System.Text.RegularExpressions;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Architecture;

/// <summary>
/// Prevents raw internal exception messages (database, RPC, crypto, or parse errors) from leaking
/// into serialized <c>AZOAResult.Message</c> error strings across stores, controllers, managers, and blockchain providers.
/// </summary>
public sealed partial class StoreExceptionRedactionGateTests
{
    private static readonly Lazy<IReadOnlyList<CSharpSource>> Production = new(CSharpSource.Production);

    public static TheoryData<string, bool, bool> Snippets => new()
    {
        { "return new AZOAResult<bool>().CaptureException(ex, $\"SurrealNftStore.Delete failed: {ex.Message}\");", true, true },
        { "return Err<ActionDefinition>($\"SurrealActionStore.Get failed: \" + ex.Message);", true, true },
        { "return Err<ActionDefinition>(ex.Message + \" during lookup\");", true, true },
        { "return new AZOAResult<ChainConfirmation> { Result = ChainConfirmation.Unknown, Message = ex.Message };", true, true },
        { "return AZOAResult<IWallet>.Failure(exception.Message);", true, true },
        { "return AZOAResult<IWallet>.Failure(exception.Message);", false, false },
        { "// {ex.Message} in a comment does not execute", true, false },
        { "/* {ex.Message} inside block comment */", true, false },
        { "_logger?.LogWarning(ex, \"Failure: {Error}\", ex.Message);", true, false },
        { "_logger.LogWarning(ex, \"Failure: {Error}\", ex.Message);", true, false },
        { "return Error<string>($\"Balance failed: {response.Error.Message}\");", true, true },
        { "_logger.LogWarning(\"Solana RPC failed (code {RpcCode}): {RpcError}\", response.Error.Code, response.Error.Message);", true, false },
        { "return new AZOAResult<bool>().CaptureException(ex, \"SurrealNftStore.Delete failed.\");", true, false },
    };

    [Theory]
    [MemberData(nameof(Snippets))]
    public void ExceptionLeakRule_IsRedOnInterpolatedOrConcatenatedMessage_AndGreenWhenStatic(
        string snippet, bool disallowBareFailurePassThrough, bool leaks)
        => HasRawExceptionMessageLeak(snippet, disallowBareFailurePassThrough).Should().Be(leaks, snippet);

    public static TheoryData<string, bool> BlockchainRpcFieldSnippets => new()
    {
        { "return Error<BigInteger>($\"Could not read balance: {response.ErrorMessage}\");", true },
        { "return Error<BigInteger>($\"Could not read balance: '{response.RawText}'\");", true },
        { "return Error<EthereumPreparationView>(\"Cancellation requires reconciliation: \" + response.ErrorMessage);", true },
        { "_logger.LogWarning(\"Ethereum RPC failed: {RpcError}\", response.ErrorMessage);", false },
        { "throw new HttpRequestException(\"Ethereum submission requires reconciliation: \" + response.ErrorMessage);", false },
        { "if (response.ErrorMessage.Contains(\"already known\", StringComparison.OrdinalIgnoreCase)) return Ok(ids);", false },
        { "return Error<BigInteger>(\"Could not read balance.\");", false },
    };

    [Theory]
    [MemberData(nameof(BlockchainRpcFieldSnippets))]
    public void BlockchainRpcFieldLeakRule_IsRedOnInterpolatedOrConcatenatedRpcFields_AndGreenWhenStaticOrLogged(
        string snippet, bool leaks)
        => HasRawBlockchainRpcFieldLeak(snippet).Should().Be(leaks, snippet);

    [Fact]
    public void SurrealStores_NeverInterpolateOrConcatenateExceptionMessagesIntoUserResults()
        => AssertPrefixRedacted("Providers/Stores/Surreal/",
            "internal SurrealDB exception text belongs in structured logs/debug Detail, never in Production AZOAResult.Message");

    [Fact]
    public void Controllers_NeverInterpolateOrConcatenateExceptionMessagesIntoUserResults()
        => AssertPrefixRedacted("Controllers/",
            "internal controller exception text must not leak into client-facing API results");

    [Fact]
    public void Managers_NeverInterpolateOrConcatenateExceptionMessagesIntoUserResults()
        => AssertPrefixRedacted("Managers/",
            "internal manager exception text (crypto/RPC) must not leak into AZOAResult.Message");

    [Fact]
    public void BlockchainProviders_NeverInterpolateOrConcatenateExceptionMessagesIntoUserResults()
    {
        AssertPrefixRedacted("Providers/Blockchain/",
            "raw upstream node/RPC/signing exceptions belong in logs and Exception, never in AZOAResult.Message",
            disallowBareFailurePassThrough: false);

        var rpcLeaks = Production.Value
            .Where(source => source.RelativePath.StartsWith("Providers/Blockchain/", StringComparison.Ordinal))
            .Where(source => HasRawBlockchainRpcFieldLeak(source.Text))
            .Select(source => source.RelativePath)
            .ToArray();

        rpcLeaks.Should().BeEmpty(
            "raw upstream RPC ErrorMessage/RawText payloads belong in structured logs, never in caller-facing AZOAResult.Message");
    }

    [Fact]
    public void SecurityCriticalServices_NeverInterpolateOrConcatenateExceptionMessagesIntoUserResults()
    {
        foreach (var prefix in new[]
        {
            "Services/Custody/",
            "Services/Commerce/",
            "Services/Fiat/",
            "Services/Reserve/",
            "Services/Sagas/",
            "Services/Wormhole/",
            "Services/CrossChainBridgeService.cs",
            "Services/WormholeAdapter.cs",
        })
        {
            AssertPrefixRedacted(prefix,
                "internal service exception text across custody/commerce/fiat/reserve/bridge/sagas must not leak to callers");
        }
    }

    private static void AssertPrefixRedacted(string pathPrefix, string because, bool disallowBareFailurePassThrough = true)
    {
        var violations = Production.Value
            .Where(source => source.RelativePath.StartsWith(pathPrefix, StringComparison.Ordinal))
            .Where(source => HasRawExceptionMessageLeak(source.Text, disallowBareFailurePassThrough))
            .Select(source => source.RelativePath)
            .ToArray();

        violations.Should().BeEmpty(because);
    }

    private static string StripNonLeakLines(string source, bool ignoreHttpRequestExceptionThrows = false)
    {
        var withoutBlockComments = BlockComments().Replace(source, string.Empty);
        return string.Join('\n', withoutBlockComments
            .Split('\n')
            .Where(line =>
            {
                var trimmed = line.TrimStart();
                return !trimmed.StartsWith("//", StringComparison.Ordinal)
                    && !trimmed.StartsWith("_logger.Log", StringComparison.Ordinal)
                    && !trimmed.StartsWith("_logger?.Log", StringComparison.Ordinal)
                    && !trimmed.StartsWith("logger.Log", StringComparison.Ordinal)
                    && !trimmed.StartsWith("logger?.Log", StringComparison.Ordinal)
                    && !(ignoreHttpRequestExceptionThrows && trimmed.StartsWith("throw new HttpRequestException(", StringComparison.Ordinal));
            }));
    }

    private static bool HasRawExceptionMessageLeak(string source, bool disallowBareFailurePassThrough)
    {
        var relevant = StripNonLeakLines(source);
        return RawExceptionInterpolation().IsMatch(relevant)
            || RawExceptionConcatenation().IsMatch(relevant)
            || RawExceptionMessageAssignment().IsMatch(relevant)
            || RawUpstreamErrorMessageLeak().IsMatch(relevant)
            || (disallowBareFailurePassThrough && RawFailureExceptionPassThrough().IsMatch(relevant));
    }

    private static bool HasRawBlockchainRpcFieldLeak(string source)
    {
        var relevant = StripNonLeakLines(source, ignoreHttpRequestExceptionThrows: true);
        return RawBlockchainRpcPayloadLeak().IsMatch(relevant);
    }

    [GeneratedRegex(@"/\*[\s\S]*?\*/", RegexOptions.CultureInvariant)]
    private static partial Regex BlockComments();

    [GeneratedRegex(@"\{(?:ex|exception)\.Message\}|\$""[^""]*\{\s*(?:ex|exception)\s*\}", RegexOptions.CultureInvariant)]
    private static partial Regex RawExceptionInterpolation();

    [GeneratedRegex(@"\+\s*(?:ex|exception)\.Message\b|\b(?:ex|exception)\.Message\s*\+", RegexOptions.CultureInvariant)]
    private static partial Regex RawExceptionConcatenation();

    [GeneratedRegex(@"\bMessage\s*=\s*(?:ex|exception)\.Message\b", RegexOptions.CultureInvariant)]
    private static partial Regex RawExceptionMessageAssignment();

    [GeneratedRegex(@"\.Failure\(\s*(?:ex|exception)\.Message\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex RawFailureExceptionPassThrough();

    [GeneratedRegex(@"\{[^}]*\.Error\.Message\}|\+\s*[\w.]+\.Error\.Message\b|\b[\w.]+\.Error\.Message\s*\+|\bMessage\s*=\s*[\w.]+\.Error\.Message\b", RegexOptions.CultureInvariant)]
    private static partial Regex RawUpstreamErrorMessageLeak();

    [GeneratedRegex(@"\{[^}]*\.(?:ErrorMessage|RawText)\}|\+\s*[\w.]+\.(?:ErrorMessage|RawText)\b|\b[\w.]+\.(?:ErrorMessage|RawText)\s*\+|\bMessage\s*=\s*[\w.]+\.(?:ErrorMessage|RawText)\b", RegexOptions.CultureInvariant)]
    private static partial Regex RawBlockchainRpcPayloadLeak();
}
