using System.Text.RegularExpressions;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Architecture;

/// <summary>Caller authority over a tenant is decided only by the resolver; see Helpers/AGENTS.md §tenant-authority-resolver.</summary>
public sealed partial class TenantAuthorityBoundaryTests
{
    /// <summary>Why a file may name the provisioning scope without making a caller-authority decision.</summary>
    private enum Lane
    {
        Resolver,
        ConsentBinding,
        StoragePredicate,
        ScopeCatalog,
    }

    private static readonly Dictionary<string, (Lane Lane, string Reason)> Allowed = new(StringComparer.Ordinal)
    {
        ["Helpers/TenantAuthorityResolver.cs"] = (Lane.Resolver, "the resolver"),
        ["Helpers/TenantAuthority.cs"] = (Lane.Resolver, "resolver family: stored-owner check behind CheckStoredOwnerAsync"),
        ["Core/AzoaScopes.cs"] = (Lane.ScopeCatalog, "the constant's definition"),
        ["Core/Networking/RateLimitPartitionKey.cs"] = (Lane.ScopeCatalog, "rate-limit partition by key scope"),
        ["Controllers/ApiKeyController.cs"] = (Lane.ScopeCatalog, "key issuance stamps the tenant scope list"),
        ["Controllers/TenantController.cs"] = (Lane.ConsentBinding, "binds the tenant credential into the consent witness"),
        ["Services/Auth/MemberHandoffService.cs"] = (Lane.ConsentBinding, "binds consent"),
        ["Services/Consent/ConsentLifecycleService.cs"] = (Lane.ConsentBinding, "binds consent"),
        ["Services/Webhooks/WebhookRegistrationManagement.cs"] = (Lane.ConsentBinding, "binds consent"),
        ["Managers/TenantCustodialAccountManager.cs"] = (Lane.ConsentBinding, "consent binding witness"),
        ["Managers/TenantManager.cs"] = (Lane.ConsentBinding, "consent fence and the child-credential scope list"),
        ["Providers/Stores/Surreal/SurrealActionWebhookDeliveryStore.Management.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/SurrealConsentLifecycleStore.Offboard.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/SurrealConsentLifecycleStore.Relinquish.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/SurrealConsentLifecycleStore.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/SurrealConsentWebhookDeliveryStore.Management.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/SurrealMemberHandoffStore.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/SurrealWalletStore.TenantBootstrap.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/SurrealWebhookRegistrationStore.Management.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/SurrealWebhookRegistrationStore.Withdrawal.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/TenantCustodialAuthorityFence.cs"] = (Lane.ConsentBinding, "consent fence"),
        ["Providers/Stores/Surreal/SurrealGovernanceStore.cs"] = (Lane.StoragePredicate, "DB-side scope predicate over stored keys"),
        ["Providers/Stores/Surreal/SurrealUserStore.cs"] = (Lane.StoragePredicate, "DB-side scope predicate over stored keys"),
    };

    [Fact]
    public void Only_the_resolver_and_classified_consent_or_storage_uses_name_the_tenant_provision_scope()
    {
        var offenders = CSharpSource.Production()
            .Where(source => NamesScope(source) && !Allowed.ContainsKey(source.RelativePath))
            .Select(source => source.RelativePath)
            .Order(StringComparer.Ordinal).ToArray();

        offenders.Should().BeEmpty("caller authority goes through TenantAuthorityResolver; classify a new consent-binding or storage-predicate use in Allowed and Helpers/AGENTS.md");
    }

    [Fact]
    public void Allow_list_has_no_stale_entries()
    {
        var mentioning = CSharpSource.Production().Where(NamesScope).Select(source => source.RelativePath).ToHashSet(StringComparer.Ordinal);

        Allowed.Keys.Where(path => !mentioning.Contains(path)).Order(StringComparer.Ordinal)
            .Should().BeEmpty("remove allow-list rows whose file no longer names the scope");
    }

    [Fact]
    public void No_production_file_checks_the_tenant_provision_scope_with_HasScope_even_through_an_alias()
    {
        var offenders = CSharpSource.Production()
            .SelectMany(source => HasScopeWithProvisionScope(source).Select(offset => source.Location(offset)))
            .Order(StringComparer.Ordinal).ToArray();

        offenders.Should().BeEmpty("a HasScope check of tenant:provision is caller authority: call TenantAuthorityResolver");
    }

    [Theory]
    [InlineData("var scope = AzoaScopes.TenantProvision; if (user.HasScope(scope)) { }", true)]
    [InlineData("const string Required = AZOA.WebAPI.Core.AzoaScopes.TenantProvision; user.HasScope(Required);", true)]
    [InlineData("string Needed => Scopes.TenantProvision; user.HasScope(Needed);", true)]
    [InlineData("var scope = \"tenant:provision\"; user.HasScope(scope);", true)]
    [InlineData("user.HasScope(AzoaScopes.TenantProvision);", true)]
    [InlineData("var scope = AzoaScopes.WalletManage; user.HasScope(scope);", false)]
    [InlineData("var held = AzoaScopes.TenantProvision; user.HasScope(other);", false)]
    public void Alias_detector_flags_only_HasScope_arguments_bound_to_the_provision_scope(string snippet, bool flagged)
    {
        HasScopeWithProvisionScope(CSharpSource.Parse("Snippet.cs", snippet)).Any().Should().Be(flagged);
    }

    /// <summary>True when the code names the constant through any qualifier, alias or using static, or spells the literal.</summary>
    private static bool NamesScope(CSharpSource source)
        => ProvisionIdentifier().IsMatch(source.Code) || source.Text.Contains("\"tenant:provision\"", StringComparison.Ordinal)
            || InterpolationHoleNamingProvision().IsMatch(source.Text);

    /// <summary>Offsets of HasScope(...) calls whose argument is the constant, the literal, or a name assigned from either in the same file.</summary>
    private static IEnumerable<int> HasScopeWithProvisionScope(CSharpSource source)
    {
        var aliases = ProvisionAssignment().Matches(source.Code).Select(match => match.Groups["name"].Value)
            .Concat(LiteralAssignment().Matches(source.Text).Select(match => match.Groups["name"].Value))
            .ToHashSet(StringComparer.Ordinal);

        foreach (Match call in HasScopeCall().Matches(source.Text))
        {
            var argument = call.Groups["argument"].Value.Trim();
            if (ProvisionIdentifier().IsMatch(argument) || argument == "\"tenant:provision\"" || aliases.Contains(argument))
                yield return call.Index;
        }
    }

    [GeneratedRegex(@"\bTenantProvision\b")]
    private static partial Regex ProvisionIdentifier();

    /// <summary>The lexer blanks interpolated strings, so a constant named inside a <c>{...}</c> hole is matched on raw text.</summary>
    [GeneratedRegex(@"\{\s*(?:[\w.]+\.)?TenantProvision\s*\}")]
    private static partial Regex InterpolationHoleNamingProvision();

    [GeneratedRegex(@"\b(?<name>[A-Za-z_]\w*)\s*=>?\s*(?:[\w.]+\.)?TenantProvision\b")]
    private static partial Regex ProvisionAssignment();

    [GeneratedRegex("\\b(?<name>[A-Za-z_]\\w*)\\s*=\\s*\"tenant:provision\"")]
    private static partial Regex LiteralAssignment();

    [GeneratedRegex(@"\bHasScope\(\s*(?<argument>[^()]*?)\s*\)")]
    private static partial Regex HasScopeCall();
}
