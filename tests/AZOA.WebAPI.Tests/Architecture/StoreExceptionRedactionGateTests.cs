using System.Text.RegularExpressions;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Architecture;

/// <summary>
/// Prevents raw internal exception messages (database table/query/parse errors) from leaking
/// into serialized <c>AZOAResult.Message</c> error strings across SurrealDB stores.
/// </summary>
public sealed partial class StoreExceptionRedactionGateTests
{
    private static readonly Lazy<IReadOnlyList<CSharpSource>> Production = new(CSharpSource.Production);

    public static TheoryData<string, bool> Snippets => new()
    {
        { "return new AZOAResult<bool>().CaptureException(ex, $\"SurrealNftStore.Delete failed: {ex.Message}\");", true },
        { "return Err<ActionDefinition>($\"SurrealActionStore.Get failed: \" + ex.Message);", true },
        { "// {ex.Message} in a comment does not execute", false },
        { "return new AZOAResult<bool>().CaptureException(ex, \"SurrealNftStore.Delete failed.\");", false },
    };

    [Theory]
    [MemberData(nameof(Snippets))]
    public void ExceptionLeakRule_IsRedOnInterpolatedOrConcatenatedMessage_AndGreenWhenStatic(string snippet, bool leaks)
        => HasRawExceptionMessageLeak(snippet).Should().Be(leaks, snippet);

    [Fact]
    public void SurrealStores_NeverInterpolateOrConcatenateExceptionMessagesIntoUserResults()
    {
        var violations = Production.Value
            .Where(source => source.RelativePath.StartsWith("Providers/Stores/Surreal/", StringComparison.Ordinal))
            .Where(source => HasRawExceptionMessageLeak(source.Text))
            .Select(source => source.RelativePath)
            .ToArray();

        violations.Should().BeEmpty(
            "internal SurrealDB exception text belongs in structured logs/debug Detail, never in Production AZOAResult.Message");
    }

    private static bool HasRawExceptionMessageLeak(string source)
    {
        var uncommented = string.Join('\n', source
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        return RawExceptionInterpolation().IsMatch(uncommented)
            || RawExceptionConcatenation().IsMatch(uncommented);
    }

    [GeneratedRegex(@"\{(?:ex|exception)\.Message\}|\{\s*(?:ex|exception)\s*\}", RegexOptions.CultureInvariant)]
    private static partial Regex RawExceptionInterpolation();

    [GeneratedRegex(@"\+\s*(?:ex|exception)\.Message\b", RegexOptions.CultureInvariant)]
    private static partial Regex RawExceptionConcatenation();
}
