using System.Text.RegularExpressions;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Architecture;

/// <summary>Caller authority over a tenant is decided only by the resolver; see Helpers/AGENTS.md §tenant-authority-resolver.</summary>
public sealed partial class TenantAuthorityBoundaryTests
{
    /// <summary>Why a member may name the provisioning scope without making a caller-authority decision.</summary>
    private enum Lane
    {
        Resolver,
        ConsentBinding,
        StoragePredicate,
        ScopeCatalog,
    }

    /// <summary>An allow-listed file: its lane, the reason, and the exact <c>Type.Member</c> names that may name the scope.</summary>
    private sealed record Entry(Lane Lane, string Reason, string[] Members);

    private static readonly Dictionary<string, Entry> Allowed = new(StringComparer.Ordinal)
    {
        ["Helpers/TenantAuthorityResolver.cs"] = new(Lane.Resolver, "the resolver", ["ProvisioningScopeGate.Scope", "ProvisioningScopeGate.HasProvisioningScope"]),
        ["Helpers/TenantAuthority.cs"] = new(Lane.Resolver, "resolver family: stored-owner check behind CheckStoredOwnerAsync", ["TenantAuthority.CheckAsync"]),
        ["Core/AzoaScopes.cs"] = new(Lane.ScopeCatalog, "the constant's definition", ["AzoaScopes.TenantProvision"]),
        ["Core/Networking/RateLimitPartitionKey.cs"] = new(Lane.ScopeCatalog, "rate-limit partition by key scope", ["RateLimitPartitionKey.Resolve"]),
        ["Controllers/ApiKeyController.cs"] = new(Lane.ScopeCatalog, "key issuance stamps the tenant scope list", ["ApiKeyController.CreateTenantKey"]),
        ["Controllers/TenantController.cs"] = new(Lane.ConsentBinding, "binds the tenant credential into the consent witness", ["TenantController.EnsureCustodialAccount", "TenantController.ProvisionChild", "TenantController.CustodialAuthorityAsync"]),
        ["Services/Auth/MemberHandoffService.cs"] = new(Lane.ConsentBinding, "binds consent", ["MemberHandoffService.IssueAsync"]),
        ["Services/Consent/ConsentLifecycleService.cs"] = new(Lane.ConsentBinding, "binds consent", ["ConsentLifecycleService.OffboardAsync", "ConsentLifecycleService.RelinquishAsync"]),
        ["Services/Webhooks/WebhookRegistrationManagement.cs"] = new(Lane.ConsentBinding, "binds consent", ["WebhookRegistrationManagement.BindAsync"]),
        ["Managers/TenantCustodialAccountManager.cs"] = new(Lane.ConsentBinding, "consent binding witness", ["TenantCustodialAccountManager.ConvergeAccountAsync"]),
        ["Managers/TenantManager.cs"] = new(Lane.ConsentBinding, "consent fence and the child-credential scope list", ["TenantManager.ProvisionChildAsync", "TenantManager.IssueChildCredentialAsync"]),
        ["Providers/Stores/Surreal/SurrealActionWebhookDeliveryStore.Management.cs"] = new(Lane.ConsentBinding, "consent fence", ["SurrealActionWebhookDeliveryStore.RetryAsync"]),
        ["Providers/Stores/Surreal/SurrealConsentLifecycleStore.Offboard.cs"] = new(Lane.ConsentBinding, "consent fence", ["SurrealConsentLifecycleStore.OffboardAsync"]),
        ["Providers/Stores/Surreal/SurrealConsentLifecycleStore.Relinquish.cs"] = new(Lane.ConsentBinding, "consent fence", ["SurrealConsentLifecycleStore.RelinquishAsync"]),
        ["Providers/Stores/Surreal/SurrealConsentLifecycleStore.cs"] = new(Lane.ConsentBinding, "consent fence", ["SurrealConsentLifecycleStore.AdmitProvisionedAsync"]),
        ["Providers/Stores/Surreal/SurrealConsentWebhookDeliveryStore.Management.cs"] = new(Lane.ConsentBinding, "consent fence", ["SurrealConsentWebhookDeliveryStore.RetryAsync"]),
        ["Providers/Stores/Surreal/SurrealMemberHandoffStore.cs"] = new(Lane.ConsentBinding, "consent fence", ["SurrealMemberHandoffStore.SaveDeliveryAsync"]),
        ["Providers/Stores/Surreal/SurrealWalletStore.TenantBootstrap.cs"] = new(Lane.ConsentBinding, "consent fence", ["SurrealWalletStore.BootstrapTenantAsync"]),
        ["Providers/Stores/Surreal/SurrealWebhookRegistrationStore.Management.cs"] = new(Lane.ConsentBinding, "consent fence", ["SurrealWebhookRegistrationStore.MutateAsync"]),
        ["Providers/Stores/Surreal/SurrealWebhookRegistrationStore.Withdrawal.cs"] = new(Lane.ConsentBinding, "consent fence", ["SurrealWebhookRegistrationStore.WithdrawAsync"]),
        ["Providers/Stores/Surreal/TenantCustodialAuthorityFence.cs"] = new(Lane.ConsentBinding, "consent fence", ["TenantCustodialAuthorityFence.CaptureAsync", "TenantCustodialAuthorityFence.Create"]),
        ["Providers/Stores/Surreal/SurrealGovernanceStore.cs"] = new(Lane.StoragePredicate, "DB-side scope predicate over stored keys", ["SurrealGovernanceStore.Admin"]),
        ["Providers/Stores/Surreal/SurrealUserStore.cs"] = new(Lane.StoragePredicate, "DB-side scope predicate over stored keys", ["SurrealUserStore.ListTenantPrincipalsPageAsync"]),
    };

    [Fact]
    public void Only_the_resolver_and_classified_consent_or_storage_members_name_the_tenant_provision_scope()
    {
        Offenders(CSharpSource.Production(), Allowed).Should().BeEmpty(
            "caller authority goes through TenantAuthorityResolver; classify a new consent-binding or storage-predicate member in Allowed and Helpers/AGENTS.md");
    }

    [Fact]
    public void Allow_list_has_no_stale_entries()
    {
        var mentioning = CSharpSource.Production()
            .SelectMany(source => NamingMembers(source).Keys.Select(member => $"{source.RelativePath}#{member}"))
            .ToHashSet(StringComparer.Ordinal);

        Allowed.SelectMany(entry => entry.Value.Members.Select(member => $"{entry.Key}#{member}"))
            .Where(entry => !mentioning.Contains(entry)).Order(StringComparer.Ordinal)
            .Should().BeEmpty("remove allow-list members that no longer name the scope");
    }

    [Fact]
    public void A_new_authority_check_in_an_allow_listed_file_outside_the_listed_members_is_reported()
    {
        const string Source = """
            namespace Demo;
            public sealed class Binder
            {
                private const string Scope = AzoaScopes.TenantProvision;
                [Authorize(Policy = "x")] public async Task<int> Bind(Guid id) { return Use(AzoaScopes.TenantProvision); }
                public bool Gate<T>(ClaimsPrincipal user) where T : class => user.HasScope(AzoaScopes.TenantProvision);
                public int Safe() { var local = new[] { 1 }; return local[0]; }
                public sealed class Nested { public bool Check(ClaimsPrincipal user) => user.HasScope("tenant:provision"); }
            }
            """;
        var parsed = new[] { CSharpSource.Parse("Services/Binder.cs", Source) };

        NamingMembers(parsed[0]).Keys.Should().BeEquivalentTo("Binder.Scope", "Binder.Bind", "Binder.Gate", "Nested.Check");

        var onlyBind = new Dictionary<string, Entry> { ["Services/Binder.cs"] = new(Lane.ConsentBinding, "test", ["Binder.Bind"]) };
        Offenders(parsed, onlyBind).Select(offender => offender.Split(' ')[1])
            .Should().BeEquivalentTo("Binder.Scope", "Binder.Gate", "Nested.Check");

        var everyMember = new Dictionary<string, Entry>
        {
            ["Services/Binder.cs"] = new(Lane.ConsentBinding, "test", ["Binder.Scope", "Binder.Bind", "Binder.Gate", "Nested.Check"]),
        };
        Offenders(parsed, everyMember).Should().BeEmpty();
        Offenders(parsed, []).Should().HaveCount(4, "an unlisted file reports every naming member");
    }

    [Fact]
    public void Char_literals_holding_braces_do_not_shift_member_attribution()
    {
        const string Source = """
            public sealed class Binder
            {
                public int Chars() { var open = '{'; var close = '}'; var paren = '('; var end = ';'; var quote = '\''; return 1; }
                public bool Second(ClaimsPrincipal user) => user.HasScope(AzoaScopes.TenantProvision);
            }
            """;

        NamingMembers(CSharpSource.Parse("Services/Binder.cs", Source)).Keys.Should().BeEquivalentTo("Binder.Second");
    }

    private static string[] Offenders(IEnumerable<CSharpSource> sources, Dictionary<string, Entry> allowed)
        => sources
            .SelectMany(source => NamingMembers(source).Select(member => (source, member)))
            .Where(pair => !(allowed.TryGetValue(pair.source.RelativePath, out var entry)
                && entry.Members.Contains(pair.member.Key, StringComparer.Ordinal)))
            .Select(pair => $"{pair.source.Location(pair.member.Value)} {pair.member.Key}")
            .Order(StringComparer.Ordinal).ToArray();

    /// <summary>Each member (<c>Type.Member</c>) that names the scope, with the offset of its first naming.</summary>
    private static Dictionary<string, int> NamingMembers(CSharpSource source)
    {
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var offset in NamingOffsets(source).Order())
            found.TryAdd(MemberAt(source, offset), offset);
        return found;
    }

    /// <summary>Offsets where the code names the constant through any qualifier, alias or using static, spells the literal, or interpolates it.</summary>
    private static IEnumerable<int> NamingOffsets(CSharpSource source)
        => ProvisionIdentifier().Matches(source.Code).Select(match => match.Index)
            .Concat(AllIndexes(source.Text, "\"tenant:provision\""))
            .Concat(InterpolationHoleNamingProvision().Matches(source.Text).Select(match => match.Index));

    private static IEnumerable<int> AllIndexes(string text, string needle)
    {
        for (var index = text.IndexOf(needle, StringComparison.Ordinal); index >= 0; index = text.IndexOf(needle, index + 1, StringComparison.Ordinal))
            yield return index;
    }

    /// <summary>"Type.Member" for the member declaration containing the offset; a type-header hit is "Type.&lt;type&gt;", a hit outside any type "&lt;file&gt;.&lt;file&gt;".</summary>
    private static string MemberAt(CSharpSource source, int offset)
    {
        var code = source.Code;
        var (typeName, bodyStart, bodyEnd) = InnermostType(code, offset);
        if (typeName is null) return "<file>.<file>";
        if (offset <= bodyStart) return $"{typeName}.<type>";

        // Walk the type body at depth 0: a member ends at ';' or at the '}' closing its block (unless an '=' makes it an initializer/expression body).
        var memberStart = bodyStart + 1;
        var depth = 0;
        var assigned = false;
        for (var index = bodyStart + 1; index < bodyEnd; index++)
        {
            var character = code[index];
            var endsMember = false;
            if (character is '(' or '[' or '{') depth++;
            else if (character is ')' or ']') depth--;
            else if (character == '}') { depth--; endsMember = depth == 0 && !assigned; }
            else if (character == '=' && depth == 0) assigned = true;
            else if (character == ';' && depth == 0) endsMember = true;

            if (!endsMember) continue;
            if (offset <= index) return $"{typeName}.{MemberName(code[memberStart..index])}";
            memberStart = index + 1;
            assigned = false;
        }

        return $"{typeName}.<type>";
    }

    /// <summary>The innermost type declaration whose body contains the offset, found by brace matching over comment-free code.</summary>
    private static (string? Name, int BodyStart, int BodyEnd) InnermostType(string code, int offset)
    {
        var stack = new Stack<(string? Name, int Start)>();
        (string? Name, int BodyStart, int BodyEnd) best = (null, 0, 0);
        var headerStart = 0;
        for (var index = 0; index < code.Length; index++)
        {
            switch (code[index])
            {
                case '{':
                    var type = TypeKeyword().Match(code[headerStart..index]);
                    stack.Push((type.Success ? type.Groups["name"].Value : null, index));
                    headerStart = index + 1;
                    break;
                case '}':
                    if (stack.Count == 0) break;
                    var (name, start) = stack.Pop();
                    if (name is not null && start < offset && offset < index && (best.Name is null || start > best.BodyStart))
                        best = (name, start, index);
                    headerStart = index + 1;
                    break;
                case ';':
                    headerStart = index + 1;
                    break;
            }
        }

        return best;
    }

    private static string MemberName(string declaration)
    {
        var text = Attribute().Replace(declaration, " ");
        var terminator = text.IndexOfAny(['(', '=', '{']);
        var name = TrailingName().Match(terminator < 0 ? text : text[..terminator]);
        return name.Success ? name.Groups["name"].Value : "<member>";
    }

    [GeneratedRegex(@"\b(?:class|struct|record|interface|enum)\s+(?<name>[A-Za-z_]\w*)")]
    private static partial Regex TypeKeyword();

    [GeneratedRegex(@"\[[^\[\]]*(?:\[[^\[\]]*\][^\[\]]*)*\]")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"(?<name>[A-Za-z_]\w*)\s*(?:<[^<>]*(?:<[^<>]*>[^<>]*)*>)?\s*$")]
    private static partial Regex TrailingName();

    [Fact]
    public void No_production_file_checks_the_tenant_provision_scope_with_HasScope_even_through_an_alias()
    {
        var offenders = CSharpSource.Production()
            .SelectMany(source => HasScopeWithProvisionScope(source)
                .Where(offset => !IsResolverMember(source, offset))
                .Select(offset => source.Location(offset)))
            .Order(StringComparer.Ordinal).ToArray();

        offenders.Should().BeEmpty("a HasScope check of tenant:provision is caller authority: call TenantAuthorityResolver");
    }

    /// <summary>The resolver lane owns the scope-only check; the same HasScope call anywhere else is a hand-rolled authority decision.</summary>
    private static bool IsResolverMember(CSharpSource source, int offset)
        => Allowed.TryGetValue(source.RelativePath, out var entry) && entry.Lane == Lane.Resolver
            && entry.Members.Contains(MemberAt(source, offset), StringComparer.Ordinal);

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
