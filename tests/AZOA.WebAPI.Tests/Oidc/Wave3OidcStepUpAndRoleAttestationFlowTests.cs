// SPDX-License-Identifier: UNLICENSED

extern alias BCCrypto2;

using System.Buffers.Text;
using System.IdentityModel.Tokens.Jwt;
using System.Numerics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Controllers.Oidc;
using AZOA.WebAPI.Controllers.StepUp;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Helpers;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Managers;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.StepUp;
using AZOA.WebAPI.Services.Oidc;
using AZOA.WebAPI.Services.Signing;
using AZOA.WebAPI.Services.StepUp;
using BCCrypto2::Org.BouncyCastle.Crypto.Generators;
using BCCrypto2::Org.BouncyCastle.Crypto.Parameters;
using BCCrypto2::Org.BouncyCastle.Crypto.Signers;
using BCCrypto2::Org.BouncyCastle.Security;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Solnet.Wallet;

namespace AZOA.WebAPI.Tests.Oidc;

/// <summary>
/// Wave 3 public-seam flow tests:
/// 1. Zero-PII keypair OIDC signup (<c>POST /connect/authorize/{requestId}/wallet-signup</c> -&gt; <c>complete</c>) with Ed25519 <c>did:key</c> and WebCrypto P-256 even when <c>Registration:Enabled=false</c>.
/// 2. <c>AZOA-APPROVE-v2</c> step-up parity (<c>keySetDigest</c>, <c>audience</c>, offline strip-resistance, cheapest-first verification, <c>GET /api/stepup/approvals/{id}</c> composite PQC proof bundle, and <c>v1</c> backward compatibility).
/// 3. Non-KYC Tier 1 <c>/api/tenant/role-attestations</c> issue, list, and revoke (plus cross-tenant / unlinked / exited-member 404 isolation).
/// </summary>
public sealed class Wave3OidcStepUpAndRoleAttestationFlowTests
{
    private const string JwtKey = "wave3-test-jwt-signing-key-with-sufficient-entropy-64-bytes!!";
    private const string Issuer = "https://azoa.home.test";
    private const string RedirectUri = "https://neos.example.test/api/v1/auth/oauth/azoa/callback";
    private static readonly BigInteger P256Order = new(
        Convert.FromHexString("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551"), isUnsigned: true, isBigEndian: true);

    [Fact]
    public async Task WalletSignup_DidKeyEd25519_And_WebCryptoP256_CreatePseudonymousOidcSession_EvenWhenRegistrationDisabled_AndCompleteAuthorize()
    {
        var harness = new Wave3OidcHarness(registrationEnabled: false);
        var tenantId = harness.SeedUser("neos-tenant");
        var clientId = await harness.SeedClientAsync(tenantId, allowSignup: true);

        // 1. Ed25519 did:key user parks prompt=create, signs AZOA-OIDC-WALLET-v1|{requestId}|{clientId}, gets FirstPartyLogin JWT, and completes OIDC authorize.
        var edKey = new Account();
        var didKey = "did:key:z" + Base58Encode([0xed, 0x01, .. edKey.PublicKey.KeyBytes]);
        var reqEd = await harness.ParkAuthorizeAsync(clientId, "create", scope: "openid azoa email");
        var msgEd = Encoding.UTF8.GetBytes($"AZOA-OIDC-WALLET-v1|{reqEd}|{clientId}");
        var sigEd = Base64Url.EncodeToString(edKey.Sign(msgEd));

        var signupEd = await harness.AuthorizeController().WalletSignUp(
            reqEd, new ClientWalletSignupRequest { Address = didKey, Signature = sigEd }, CancellationToken.None);
        var createdEd = signupEd.Should().BeOfType<ObjectResult>().Subject;
        createdEd.StatusCode.Should().Be(StatusCodes.Status201Created);
        var edSession = createdEd.Value.Should().BeOfType<ClientWalletSignupResponse>().Subject;
        edSession.Created.Should().BeTrue();
        edSession.Token.Should().NotBeNullOrWhiteSpace();

        // Single-use signup_claimed CAS: a second wallet-signup on the same parked request fails 409 Conflict.
        var replaySameReq = await harness.AuthorizeController().WalletSignUp(
            reqEd, new ClientWalletSignupRequest { Address = didKey, Signature = sigEd }, CancellationToken.None);
        replaySameReq.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);

        // Complete the parked OIDC authorize request using the issued FirstPartyLogin token -> creates active tenant membership + authorization code.
        var completedEd = await harness.AccountControllerForJwt(edSession.Token).Complete(
            reqEd, new CompleteAuthorizeRequest { Consent = true, ShareAzoaId = true }, CancellationToken.None);
        var redirectEd = completedEd.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RedirectResponse>().Subject;
        redirectEd.RedirectUri.Should().StartWith(RedirectUri + "?code=");
        (await harness.OidcStore.GetMembershipAsync(tenantId.ToString("N"), edSession.UserId.ToString("N"), CancellationToken.None))
            .Should().Match<TenantMembership>(m => m != null && m.Status == "active" && m.ShareAzoaId);

        // Re-authenticating the SAME did:key on a fresh authorize request locates the existing user (200 OK, Created == false).
        var reqEd2 = await harness.ParkAuthorizeAsync(clientId, "create");
        var sigEd2 = Convert.ToHexStringLower(edKey.Sign(Encoding.UTF8.GetBytes($"AZOA-OIDC-WALLET-v1|{reqEd2}|{clientId}")));
        var existingEd = await harness.AuthorizeController().WalletSignUp(
            reqEd2, new ClientWalletSignupRequest { Address = didKey, ChainType = "did:key", Signature = sigEd2 }, CancellationToken.None);
        var existingObj = existingEd.Should().BeOfType<ObjectResult>().Subject;
        existingObj.StatusCode.Should().Be(StatusCodes.Status200OK);
        var existingSession = existingObj.Value.Should().BeOfType<ClientWalletSignupResponse>().Subject;
        existingSession.Created.Should().BeFalse();
        existingSession.UserId.Should().Be(edSession.UserId);

        // 2. Browser WebCrypto P-256 (uncompressed 65-byte raw public key, chainType = "es256", low-S P1363 signature) ALSO succeeds on closed node.
        using var webCryptoKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = webCryptoKey.ExportParameters(false).Q;
        byte[] uncompressedP256 = [0x04, .. q.X!, .. q.Y!];
        var reqP256 = await harness.ParkAuthorizeAsync(clientId, "create");
        var msgP256 = Encoding.UTF8.GetBytes($"AZOA-OIDC-WALLET-v1|{reqP256}|{clientId}");
        var sigP256 = Base64Url.EncodeToString(SignLowSP256(webCryptoKey, msgP256));

        var signupP256 = await harness.AuthorizeController().WalletSignUp(
            reqP256,
            new ClientWalletSignupRequest
            {
                Address = Base64Url.EncodeToString(uncompressedP256),
                ChainType = "es256",
                Signature = sigP256,
            },
            CancellationToken.None);
        var createdP256 = signupP256.Should().BeOfType<ObjectResult>().Subject;
        createdP256.StatusCode.Should().Be(StatusCodes.Status201Created);
        createdP256.Value.Should().BeOfType<ClientWalletSignupResponse>().Which.UserId.Should().NotBe(edSession.UserId);
    }

    [Fact]
    public async Task WalletSignup_RefusesIneligibleRequestsWith404_AndRejectsCrossRequestReplayWithoutSpendingClaim()
    {
        var harness = new Wave3OidcHarness(registrationEnabled: false);
        var closedClient = await harness.SeedClientAsync(tenantId: null, allowSignup: false);
        var openClient = await harness.SeedClientAsync(tenantId: null, allowSignup: true);
        var edKey = new Account();
        var didKey = "did:key:z" + Base58Encode([0xed, 0x01, .. edKey.PublicKey.KeyBytes]);

        var ineligible = new[]
        {
            await harness.ParkAuthorizeAsync(closedClient, "create"),
            await harness.ParkAuthorizeAsync(openClient, prompt: null),
            await harness.ParkAuthorizeAsync(openClient, prompt: "login"),
            "unknown-request-id",
        };
        foreach (var reqId in ineligible)
        {
            var sig = Base64Url.EncodeToString(edKey.Sign(Encoding.UTF8.GetBytes($"AZOA-OIDC-WALLET-v1|{reqId}|{openClient}")));
            var res = await harness.AuthorizeController().WalletSignUp(
                reqId, new ClientWalletSignupRequest { Address = didKey, Signature = sig }, CancellationToken.None);
            res.Should().BeOfType<ObjectResult>(reqId).Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        }

        // Signature over another requestId fails 400 invalid_grant without spending signup_claimed, so the genuine signature still succeeds.
        var liveReq = await harness.ParkAuthorizeAsync(openClient, "create");
        var wrongBoundSig = Base64Url.EncodeToString(edKey.Sign(Encoding.UTF8.GetBytes($"AZOA-OIDC-WALLET-v1|other-req|{openClient}")));
        var badAttempt = await harness.AuthorizeController().WalletSignUp(
            liveReq, new ClientWalletSignupRequest { Address = didKey, Signature = wrongBoundSig }, CancellationToken.None);
        badAttempt.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var validSig = Base64Url.EncodeToString(edKey.Sign(Encoding.UTF8.GetBytes($"AZOA-OIDC-WALLET-v1|{liveReq}|{openClient}")));
        var goodAttempt = await harness.AuthorizeController().WalletSignUp(
            liveReq, new ClientWalletSignupRequest { Address = didKey, Signature = validSig }, CancellationToken.None);
        goodAttempt.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status201Created);
    }

    [Fact]
    public async Task StepUpV2_ExposesFullCompositePqcBundleOnGet_RejectsOfflineStrippingAndAudienceMismatch_ShedsCheapestFirst_AndKeepsV1Compatible()
    {
        var harness = new Wave3StepUpHarness();
        var (requestId, device) = await harness.CreatePendingClientApprovalAsync();

        // Device fetches pending request -> verifies AZOA-APPROVE-v2 + keySetDigest + audience.
        var listResult = await harness.ControllerForDevice(device).ListForDevice(device.DeviceId, CancellationToken.None);
        var pendingList = listResult.Should().BeOfType<ObjectResult>().Which.Value.Should().BeAssignableTo<IReadOnlyList<JsonElement>>().Subject;
        var pendingRequest = pendingList.Should().ContainSingle().Subject;
        pendingRequest.GetProperty("context").GetString().Should().Be(ApprovalEnvelope.ContextV2);
        pendingRequest.GetProperty("audience").GetString().Should().Be(harness.ClientId);
        var expectedKeySetDigest = ApprovalEnvelope.ComputeKeySetDigest(device.EnrolledKeys);
        pendingRequest.GetProperty("keySetDigest").GetString().Should().Be(expectedKeySetDigest);

        // Device signs canonical v2 request with BOTH ES256 and ML-DSA-65 and submits decision.
        var signatures = device.SignCanonical(pendingRequest.GetRawText());
        var decideResult = await harness.ControllerForDevice(device).Decide(
            requestId, new DeviceDecisionRequest { Signatures = signatures.ToList() }, CancellationToken.None);
        decideResult.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status200OK);

        // Relying party (NEOS) polls GET /api/stepup/approvals/{id} and receives full {requestCanonical, signatures, keySetDigest}
        // preserving the 3,309-byte ML-DSA-65 post-quantum signature for direct composite verification!
        var pollResult = await harness.ControllerForRpTenant().Get(requestId, CancellationToken.None);
        var status = pollResult.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ApprovalStatusResponse>().Subject;
        status.Status.Should().Be("approved");
        status.KeySetDigest.Should().Be(expectedKeySetDigest);
        status.RequestCanonical.Should().NotBeNullOrEmpty();
        status.Signatures.Should().HaveCount(2);
        status.Signatures!.Select(s => s.Alg).Should().BeEquivalentTo([StepUpAlgorithms.Es256, StepUpAlgorithms.MlDsa65]);

        // External/offline verifier (NEOS) verifies the composite bundle directly, and rejects a stripped ES256-only keyset with KEYSET_MISMATCH!
        var verifier = new ApprovalVerifier([new Es256Suite(), new MlDsa65Suite()]);
        verifier.Verify(
                status.RequestCanonical!,
                device.EnrolledKeys,
                [StepUpAlgorithms.Es256, StepUpAlgorithms.MlDsa65],
                status.Signatures!,
                harness.NowSeconds,
                expectedAudience: harness.ClientId)
            .Should().BeNull();

        var strippedEs256OnlyKeys = device.EnrolledKeys.Where(k => k.Alg == StepUpAlgorithms.Es256).ToList();
        var strippedEs256OnlySigs = status.Signatures!.Where(s => s.Alg == StepUpAlgorithms.Es256).ToList();
        verifier.Verify(
                status.RequestCanonical!,
                strippedEs256OnlyKeys,
                [StepUpAlgorithms.Es256],
                strippedEs256OnlySigs,
                harness.NowSeconds,
                expectedAudience: harness.ClientId)
            .Should().Be("KEYSET_MISMATCH");

        verifier.Verify(
                status.RequestCanonical!,
                device.EnrolledKeys,
                [StepUpAlgorithms.Es256, StepUpAlgorithms.MlDsa65],
                status.Signatures!,
                harness.NowSeconds,
                expectedAudience: "azoa_wrong_client")
            .Should().Be("AUDIENCE_MISMATCH");

        // Cheapest-first DoS shedding: enroll keys in reverse [ML-DSA-65, ES256] order and corrupt ES256 -> ML-DSA-65 Verify is never invoked.
        var orderLog = new List<string>();
        var instrumentedVerifier = new ApprovalVerifier([
            new RecordingSuite(new MlDsa65Suite(), orderLog),
            new RecordingSuite(new Es256Suite(), orderLog),
        ]);
        var reversedEnrolled = device.EnrolledKeys.OrderByDescending(k => k.Alg, StringComparer.Ordinal).ToList();
        var badEs256Sigs = status.Signatures!
            .Select(s => s.Alg == StepUpAlgorithms.Es256 ? new SignatureEntryDto { Alg = s.Alg, KeyId = s.KeyId, Sig = Base64Url.EncodeToString(new byte[64]) } : s)
            .ToList();
        instrumentedVerifier.Verify(
                status.RequestCanonical!,
                reversedEnrolled,
                [StepUpAlgorithms.Es256, StepUpAlgorithms.MlDsa65],
                badEs256Sigs,
                harness.NowSeconds)
            .Should().Be("BAD_SIGNATURE");
        orderLog.Should().Equal([StepUpAlgorithms.Es256], "cheapest ES256 check sheds corrupted requests before expensive ML-DSA-65 verification");

        // Backward compatibility: legacy AZOA-APPROVE-v1 canonical envelope without keySetDigest continues to verify cleanly.
        var v1Built = ApprovalEnvelope.Build(
            "legacy-v1-req", Issuer, harness.PersonId.ToString("N"), device.DeviceId,
            "governance.ratify", "Ratify v1", new JsonObject { ["tenant"] = harness.TenantId.ToString("N") },
            harness.Clock.GetUtcNow(), harness.Clock.GetUtcNow().AddMinutes(2));
        var v1Sigs = device.SignCanonical(v1Built.Canonical);
        verifier.Verify(v1Built.Canonical, device.EnrolledKeys, [StepUpAlgorithms.Es256, StepUpAlgorithms.MlDsa65], v1Sigs, harness.NowSeconds)
            .Should().BeNull();
    }

    [Fact]
    public void StepUpV2_MatchesCrossRuntimeKatFixture_ByteForByte()
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Oidc", "Fixtures", "azoa-approve-v2-kat.json");
        var fixture = JsonNode.Parse(File.ReadAllText(fixturePath, Encoding.UTF8))!.AsObject();

        var enrolled = fixture["enrolledKeys"]!.AsArray()
            .Select(node => new EnrolledKey(
                node!["alg"]!.GetValue<string>(),
                node["keyId"]!.GetValue<string>(),
                Base64Url.DecodeFromChars(node["publicKeyBase64Url"]!.GetValue<string>())))
            .ToList();

        var expected = fixture["expected"]!.AsObject();
        var keySetDigest = ApprovalEnvelope.ComputeKeySetDigest(enrolled);
        keySetDigest.Should().Be(expected["keySetDigest"]!.GetValue<string>());

        var detailNode = fixture["detail"]!.AsObject();
        ApprovalEnvelope.DigestDetail(detailNode.DeepClone()).Should().Be(expected["actionDigest"]!.GetValue<string>());

        var cases = expected["cases"]!.AsObject();
        foreach (var caseName in new[] { "withAudience", "withoutAudience" })
        {
            var caseObj = cases[caseName]!.AsObject();
            var req = caseObj["request"]!.AsObject();
            var action = req["action"]!.AsObject();
            var issuedAt = DateTimeOffset.FromUnixTimeSeconds(req["issuedAt"]!.GetValue<long>());
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(req["expiresAt"]!.GetValue<long>());
            var audience = req["audience"]?.GetValue<string>();

            var built = ApprovalEnvelope.BuildV2(
                req["requestId"]!.GetValue<string>(),
                req["issuer"]!.GetValue<string>(),
                req["subject"]!.GetValue<string>(),
                req["deviceId"]!.GetValue<string>(),
                keySetDigest,
                action["kind"]!.GetValue<string>(),
                action["summary"]!.GetValue<string>(),
                detailNode.DeepClone().AsObject(),
                issuedAt,
                expiresAt,
                audience);

            built.Canonical.Should().Be(caseObj["canonicalJson"]!.GetValue<string>());
            ApprovalEnvelope.DigestBytes(Encoding.UTF8.GetBytes(built.Canonical))
                .Should().Be(caseObj["signingPayloadSha3_256"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task TenantRoleAttestations_IssuesListsAndRevokesNonKycRolesForLinkedMembers_AndIsolatesUnlinkedOrExitedSubjectsWith404()
    {
        var harness = new Wave3OidcHarness(registrationEnabled: false);
        var tenantA = harness.SeedUser("neos-ecosystem-a");
        var tenantB = harness.SeedUser("neos-ecosystem-b");
        var member = harness.SeedUser("pseudonymous-tier1-member", isVerified: false); // Zero KYC!
        var stranger = harness.SeedUser("unlinked-stranger", isVerified: false);
        var clientA = await harness.SeedClientAsync(tenantA, allowSignup: true);

        // Link member to tenantA via OIDC membership + pairwise subject (zero KYC).
        const string pairwiseSub = "pw_sub_neos_member_1";
        await harness.LinkOidcMemberAsync(tenantA, clientA, member, pairwiseSub);

        var controllerA = harness.RoleAttestationsControllerForTenantKey(tenantA);
        var controllerB = harness.RoleAttestationsControllerForTenantKey(tenantB);

        // 1. Issue role attestation via pairwise (clientId, sub) without knowing raw azoa_id and with zero KYC!
        var issueRes = await controllerA.Issue(new IssueRoleAttestationRequest
        {
            ClientId = clientA,
            Sub = pairwiseSub,
            Scope = "domain:stewardship",
            Role = "lead_link",
            SourceRef = "neos:decision:dr-2026-101",
        }, CancellationToken.None);
        var issued = issueRes.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AZOAResult<TenantRoleAttestationResponse>>().Which.Result!;
        issued.TenantId.Should().Be(tenantA);
        issued.RecipientUserId.Should().Be(member);
        issued.Scope.Should().Be("domain:stewardship");
        issued.Role.Should().Be("lead_link");
        issued.Status.Should().Be("active");

        // 2. Unlinked stranger and foreign tenant are both refused with 404 NotFound (no user-enumeration oracle).
        var unlinkedAttempt = await controllerA.Issue(new IssueRoleAttestationRequest
        {
            RecipientUserId = stranger,
            Role = "steward",
        }, CancellationToken.None);
        unlinkedAttempt.Result.Should().BeOfType<NotFoundObjectResult>();

        var foreignRevoke = await controllerB.Revoke(issued.AttestationId, new RevokeRoleAttestationRequest { Reason = "hostile" }, CancellationToken.None);
        foreignRevoke.Result.Should().BeOfType<NotFoundObjectResult>();

        // 3. Delegated child credentials cannot call tenant role-attestation endpoints (401 Unauthorized).
        var childController = harness.RoleAttestationsControllerForChildToken(tenantA, member);
        (await childController.List(null, null, true, CancellationToken.None)).Result.Should().BeOfType<UnauthorizedResult>();

        // 4. List active attestations for tenantA, then revoke idempotently.
        var listed = (await controllerA.List(member, "domain:stewardship", activeOnly: true, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AZOAResult<IReadOnlyList<TenantRoleAttestationResponse>>>().Which.Result!;
        listed.Should().ContainSingle(a => a.AttestationId == issued.AttestationId);

        var revoked = (await controllerA.Revoke(issued.AttestationId, new RevokeRoleAttestationRequest { Reason = "term_completed" }, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AZOAResult<TenantRoleAttestationResponse>>().Which.Result!;
        revoked.Status.Should().Be("revoked");
        revoked.RevokeReason.Should().Be("term_completed");
        revoked.RevokedAt.Should().NotBeNull();

        // Active-only list is now empty; idempotent DELETE on already-revoked attestation returns 200 OK.
        var activeAfterRevoke = (await controllerA.List(member, null, activeOnly: true, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AZOAResult<IReadOnlyList<TenantRoleAttestationResponse>>>().Which.Result!;
        activeAfterRevoke.Should().BeEmpty();

        (await controllerA.Delete(issued.AttestationId, "term_completed", CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>();

        // 5. Once member leaves the site (membership status = "left"), new role attestations are refused with 404.
        await harness.OidcStore.UpsertMembershipAsync(new TenantMembership
        {
            Id = OidcIds.Hash(tenantA.ToString("N"), member.ToString("N")),
            TenantId = tenantA.ToString("N"),
            UserId = member.ToString("N"),
            Status = "left",
            JoinedAt = harness.Clock.GetUtcNow().AddDays(-1),
            EndedAt = harness.Clock.GetUtcNow(),
        }, CancellationToken.None);

        var afterExit = await controllerA.Issue(new IssueRoleAttestationRequest
        {
            RecipientUserId = member,
            Role = "steward",
        }, CancellationToken.None);
        afterExit.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    private static byte[] SignLowSP256(ECDsa key, byte[] payload)
    {
        var sig = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var s = new BigInteger(sig.AsSpan(32, 32), isUnsigned: true, isBigEndian: true);
        if (s <= P256Order / 2) return sig;
        var low = (P256Order - s).ToByteArray(isUnsigned: true, isBigEndian: true);
        var normalized = (byte[])sig.Clone();
        Array.Clear(normalized, 32, 32);
        low.CopyTo(normalized, 64 - low.Length);
        return normalized;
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

    private sealed class RecordingSuite(IStepUpSignatureSuite inner, List<string> calls) : IStepUpSignatureSuite
    {
        public string Algorithm => inner.Algorithm;
        public bool IsValidPublicKey(byte[] publicKey) => inner.IsValidPublicKey(publicKey);
        public bool Verify(byte[] signature, byte[] message, byte[] publicKey)
        {
            calls.Add(inner.Algorithm);
            return inner.Verify(signature, message, publicKey);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "AZOA.WebAPI.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Wave3OidcHarness
    {
        public FixedTimeProvider Clock { get; } = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        public InMemoryOidcStore OidcStore { get; } = new();
        private readonly InMemoryUserStore _users = new();
        private readonly InMemoryRoleAttestationStore _attestationStore = new();
        private readonly IConfiguration _config;
        private readonly IOidcAuthorizeService _authorize;
        private readonly IOidcSignupService _signup;
        private readonly IOidcMembershipService _memberships;
        private readonly IOidcEmailProofService _emailProof = Mock.Of<IOidcEmailProofService>();
        private readonly ITenantRoleAttestationService _roleAttestations;

        public Wave3OidcHarness(bool registrationEnabled)
        {
            _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = JwtKey,
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = "azoa-api",
                ["Registration:Enabled"] = registrationEnabled ? "true" : "false",
            }).Build();

            var oidcOptions = Options.Create(new OidcOptions
            {
                Issuer = Issuer,
                FrontendBaseUrl = "https://azoa.home.test",
                PairwiseSecret = "0123456789abcdef0123456789abcdef0123456789abcdef",
            });

            var env = new TestHostEnvironment();
            var userManager = new UserManager(_users, _config, environment: env, oidcStore: OidcStore, clock: Clock);
            var walletAuth = new WalletAuthManager(
                Mock.Of<IWalletAuthChallengeStore>(),
                Mock.Of<IWalletAuthClaimTokenStore>(),
                _users,
                new WalletSignatureVerifier(),
                _config,
                env,
                oidcStore: OidcStore,
                clock: Clock);

            _authorize = new OidcAuthorizeService(OidcStore, _users, oidcOptions, env, Clock);
            _signup = new OidcSignupService(OidcStore, userManager, new OidcSignupThrottle(Clock), oidcOptions, walletAuth);
            _memberships = Mock.Of<IOidcMembershipService>();

            var consents = new Mock<IConsentManager>();
            consents.Setup(c => c.ListForTenantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(AZOAResult<IEnumerable<ConsentGrant>>.Success([]));
            _roleAttestations = new TenantRoleAttestationService(_attestationStore, OidcStore, consents.Object, _users, Clock);
        }

        public Guid SeedUser(string handle, bool isVerified = false)
        {
            var user = new User
            {
                Id = Guid.NewGuid(),
                Username = handle,
                Email = $"{handle}@test.local",
                PasswordHash = "hash",
                IsActive = true,
                IsVerified = isVerified,
            };
            _users.Seed(user);
            return user.Id;
        }

        public async Task<string> SeedClientAsync(Guid? tenantId, bool allowSignup)
        {
            var id = "azoa_" + Guid.NewGuid().ToString("N")[..16];
            await OidcStore.CreateClientAsync(new OidcClient
            {
                Id = id,
                DisplayName = "NEOS Governance",
                VerifiedDomain = "neos.example.test",
                TenantId = tenantId?.ToString("N"),
                AllowSignup = allowSignup,
                Status = "active",
                RedirectUris = [RedirectUri],
                CreatedAt = Clock.GetUtcNow(),
            }, CancellationToken.None);
            return id;
        }

        public async Task LinkOidcMemberAsync(Guid tenantId, string clientId, Guid userId, string pairwiseSub)
        {
            var tenantN = tenantId.ToString("N");
            var userN = userId.ToString("N");
            await OidcStore.UpsertMembershipAsync(new TenantMembership
            {
                Id = OidcIds.Hash(tenantN, userN),
                TenantId = tenantN,
                UserId = userN,
                Status = "active",
                JoinedAt = Clock.GetUtcNow(),
            }, CancellationToken.None);
            await OidcStore.UpsertConsentAsync(new OidcClientConsent
            {
                Id = OidcIds.Hash(userN, clientId),
                UserId = userN,
                ClientId = clientId,
                GrantedScopes = "openid azoa",
                GrantedAt = Clock.GetUtcNow(),
            }, CancellationToken.None);
            await OidcStore.GetOrCreatePairwiseAsync(new OidcPairwiseSubject
            {
                Id = OidcIds.Hash(clientId, userN),
                ClientId = clientId,
                UserId = userN,
                Sub = pairwiseSub,
            }, CancellationToken.None);
        }

        public async Task<string> ParkAuthorizeAsync(string clientId, string? prompt, string scope = "openid azoa")
        {
            var verifier = OidcIds.RandomToken(32);
            var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var query = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["client_id"] = [clientId],
                ["redirect_uri"] = [RedirectUri],
                ["response_type"] = ["code"],
                ["scope"] = [scope],
                ["code_challenge"] = [challenge],
                ["code_challenge_method"] = ["S256"],
                ["nonce"] = ["n-" + Guid.NewGuid().ToString("N")],
                ["state"] = ["s-1"],
            };
            if (prompt is not null) query["prompt"] = [prompt];
            var location = await _authorize.BeginAsync(query, CancellationToken.None);
            var idx = location.IndexOf("request=", StringComparison.Ordinal);
            idx.Should().BeGreaterThan(0, $"expected parked authorize redirect, got {location}");
            return Uri.UnescapeDataString(location[(idx + "request=".Length)..]);
        }

        public OidcAuthorizeController AuthorizeController()
            => new(_authorize, _signup)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };

        public OidcAccountController AccountControllerForJwt(string jwt)
        {
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            var principal = handler.ValidateToken(jwt, new TokenValidationParameters
            {
                ValidIssuer = Issuer,
                ValidAudience = "azoa-api",
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey)),
                ValidateLifetime = false,
            }, out _);
            return new OidcAccountController(_authorize, _memberships, _emailProof)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = principal },
                },
            };
        }

        public TenantRoleAttestationsController RoleAttestationsControllerForTenantKey(Guid tenantId)
        {
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, tenantId.ToString()),
                new Claim("sub", tenantId.ToString()),
                new Claim("AuthMethod", "ApiKey"),
                new Claim("ApiKeyId", Guid.NewGuid().ToString()),
            };
            return new TenantRoleAttestationsController(_roleAttestations)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey")),
                    },
                },
            };
        }

        public TenantRoleAttestationsController RoleAttestationsControllerForChildToken(Guid actingTenantId, Guid childUserId)
        {
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, childUserId.ToString()),
                new Claim(AzoaClaims.TokenUse, AzoaClaims.TokenUseChild),
                new Claim("act_as_tenant", actingTenantId.ToString()),
            };
            return new TenantRoleAttestationsController(_roleAttestations)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")),
                    },
                },
            };
        }
    }

    private sealed class Wave3StepUpHarness
    {
        public FixedTimeProvider Clock { get; } = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        public long NowSeconds => Clock.GetUtcNow().ToUnixTimeSeconds();
        public Guid TenantId { get; } = Guid.NewGuid();
        public Guid PersonId { get; } = Guid.NewGuid();
        public string ClientId { get; } = "azoa_neos_rp";
        public string PairwiseSub { get; } = "pw_neos_steward_42";

        private readonly InMemoryStepUpApprovalStore _approvals = new();
        private readonly InMemoryStepUpDeviceStore _devices = new();
        private readonly StepUpApprovalService _service;

        public Wave3StepUpHarness()
        {
            var oidc = new Mock<IStepUpOidcDirectory>();
            oidc.Setup(o => o.GetActiveClientAsync(ClientId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StepUpClient(ClientId, TenantId.ToString("N"), null, "NEOS", "neos.example.test"));
            oidc.Setup(o => o.ResolveUserAsync(ClientId, PairwiseSub, It.IsAny<CancellationToken>()))
                .ReturnsAsync(PersonId.ToString("N"));
            oidc.Setup(o => o.HasLiveRelationshipAsync(ClientId, TenantId.ToString("N"), PersonId.ToString("N"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            oidc.Setup(o => o.GetPairwiseSubAsync(ClientId, PersonId.ToString("N"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(PairwiseSub);

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Oidc:Issuer"] = Issuer,
            }).Build();

            _service = new StepUpApprovalService(
                _approvals,
                _devices,
                Mock.Of<IStepUpWebhookStore>(),
                oidc.Object,
                new ApprovalVerifier([new Es256Suite(), new MlDsa65Suite()]),
                Options.Create(new StepUpOptions()),
                config,
                Clock);
        }

        public async Task<(string RequestId, HybridTestDevice Device)> CreatePendingClientApprovalAsync()
        {
            var device = new HybridTestDevice("dev_" + Guid.NewGuid().ToString("N")[..12]);
            await _devices.CreateAsync(device.ToRecord(PersonId.ToString("N"), Clock.GetUtcNow()), CancellationToken.None);

            var controller = ControllerForRpTenant();
            controller.ControllerContext.HttpContext.Request.Headers["Idempotency-Key"] = Guid.NewGuid().ToString("N");
            var created = await controller.Create(new CreateApprovalRequest
            {
                ClientId = ClientId,
                Sub = PairwiseSub,
                ActionKind = "governance.ratify",
                Summary = "Ratify NEOS Agreement v1.0",
                ResourceType = "agreement",
                ResourceId = "agr-101",
                Detail = JsonDocument.Parse("{\"ecosystem\":\"omnione\"}").RootElement.Clone(),
            }, CancellationToken.None);

            var body = created.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ApprovalCreatedResponse>().Subject;
            return (body.RequestId, device);
        }

        public StepUpApprovalsController ControllerForRpTenant()
        {
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, TenantId.ToString()),
                new Claim("sub", TenantId.ToString()),
                new Claim("AuthMethod", "ApiKey"),
                new Claim("scope", AzoaScopes.StepUpRequest),
            };
            return new StepUpApprovalsController(_service)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey")),
                    },
                },
            };
        }

        public StepUpApprovalsController ControllerForDevice(HybridTestDevice device)
        {
            var http = new DefaultHttpContext();
            http.Request.Headers[StepUpErrorCodes.DeviceTokenHeader] = device.DeviceToken;
            return new StepUpApprovalsController(_service)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };
        }
    }

    private sealed class HybridTestDevice
    {
        private readonly ECDsa _es256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly MLDsaPrivateKeyParameters _mlDsaPrivate;
        private readonly byte[] _mlDsaPublic;

        public HybridTestDevice(string deviceId)
        {
            DeviceId = deviceId;
            DeviceToken = $"{deviceId}.{OidcIds.RandomToken(24)}";
            var gen = new MLDsaKeyPairGenerator();
            gen.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), MLDsaParameters.ml_dsa_65));
            var pair = gen.GenerateKeyPair();
            _mlDsaPrivate = (MLDsaPrivateKeyParameters)pair.Private;
            _mlDsaPublic = ((MLDsaPublicKeyParameters)pair.Public).GetEncoded();

            var q = _es256.ExportParameters(false).Q;
            byte[] esCompressed = [(byte)(q.Y![^1] % 2 == 0 ? 0x02 : 0x03), .. q.X!];
            EnrolledKeys =
            [
                new EnrolledKey(StepUpAlgorithms.Es256, "es256-1", esCompressed),
                new EnrolledKey(StepUpAlgorithms.MlDsa65, "mldsa-1", _mlDsaPublic),
            ];
        }

        public string DeviceId { get; }
        public string DeviceToken { get; }
        public IReadOnlyList<EnrolledKey> EnrolledKeys { get; }

        public StepUpDevice ToRecord(string userId, DateTimeOffset now) => new()
        {
            Id = DeviceId,
            UserId = userId,
            Label = "PQC Phone",
            KeysJson = JsonSerializer.Serialize(EnrolledKeys.Select(k => new DeviceKeyDto
            {
                Alg = k.Alg,
                KeyId = k.KeyId,
                PublicKey = Base64Url.EncodeToString(k.PublicKey),
            })),
            TokenDigest = OpaqueTokenDigest.Compute(DeviceToken),
            State = "active",
            EnrolledAt = now,
        };

        public IReadOnlyList<SignatureEntryDto> SignCanonical(string canonicalJson)
        {
            var payload = Encoding.UTF8.GetBytes(canonicalJson);
            var mlSigner = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
            mlSigner.Init(true, _mlDsaPrivate);
            mlSigner.BlockUpdate(payload, 0, payload.Length);

            return
            [
                new SignatureEntryDto
                {
                    Alg = StepUpAlgorithms.Es256,
                    KeyId = "es256-1",
                    Sig = Base64Url.EncodeToString(SignLowSP256(_es256, payload)),
                },
                new SignatureEntryDto
                {
                    Alg = StepUpAlgorithms.MlDsa65,
                    KeyId = "mldsa-1",
                    Sig = Base64Url.EncodeToString(mlSigner.GenerateSignature()),
                },
            ];
        }
    }

    private sealed class InMemoryRoleAttestationStore : ITenantRoleAttestationStore
    {
        private readonly Dictionary<string, TenantRoleAttestation> _rows = new(StringComparer.Ordinal);

        public Task<TenantRoleAttestation?> GetByTenantAndIdAsync(string tenantId, string attestationId, CancellationToken ct)
            => Task.FromResult(_rows.TryGetValue(attestationId, out var row) && row.TenantId == tenantId ? Clone(row) : null);

        public Task<IReadOnlyList<TenantRoleAttestation>> ListByTenantAsync(string tenantId, string? userId, CancellationToken ct)
        {
            IReadOnlyList<TenantRoleAttestation> list = _rows.Values
                .Where(r => r.TenantId == tenantId && (string.IsNullOrEmpty(userId) || r.UserId == userId))
                .Select(Clone)
                .ToList();
            return Task.FromResult(list);
        }

        public Task UpsertForTenantAsync(TenantRoleAttestation attestation, CancellationToken ct)
        {
            _rows[attestation.Id] = Clone(attestation);
            return Task.CompletedTask;
        }

        public Task<TenantRoleAttestation?> TryRevokeForTenantAsync(
            TenantRoleAttestation current, string? reason, DateTimeOffset now, CancellationToken ct)
        {
            if (!_rows.TryGetValue(current.Id, out var stored)
                || stored.TenantId != current.TenantId
                || stored.Status != "active"
                || stored.StateVersion != current.StateVersion)
            {
                return Task.FromResult<TenantRoleAttestation?>(null);
            }

            var updated = Clone(stored);
            updated.Status = "revoked";
            updated.RevokedAt = now;
            updated.RevokeReason = reason;
            updated.StateVersion = current.StateVersion + 1;
            _rows[current.Id] = updated;
            return Task.FromResult<TenantRoleAttestation?>(Clone(updated));
        }

        private static TenantRoleAttestation Clone(TenantRoleAttestation row) => new()
        {
            Id = row.Id,
            TenantId = row.TenantId,
            UserId = row.UserId,
            Scope = row.Scope,
            Role = row.Role,
            SourceRef = row.SourceRef,
            RevokeReason = row.RevokeReason,
            Status = row.Status,
            IssuedAt = row.IssuedAt,
            RevokedAt = row.RevokedAt,
            StateVersion = row.StateVersion,
        };
    }

    private sealed class InMemoryStepUpDeviceStore : IStepUpDeviceStore
    {
        private readonly Dictionary<string, StepUpDevice> _devices = new(StringComparer.Ordinal);
        public Task CreateAsync(StepUpDevice device, CancellationToken ct) { _devices[device.Id] = device; return Task.CompletedTask; }
        public Task<StepUpDevice?> GetAsync(string deviceId, CancellationToken ct) => Task.FromResult(_devices.GetValueOrDefault(deviceId));
        public Task<IReadOnlyList<StepUpDevice>> ListForUserAsync(string userId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<StepUpDevice>>(_devices.Values.Where(d => d.UserId == userId).ToList());
        public Task<bool> TryChangeStateAsync(StepUpDevice device, string newState, DateTimeOffset? removalEffectiveAt, CancellationToken ct)
        {
            device.State = newState;
            device.RemovalEffectiveAt = removalEffectiveAt;
            return Task.FromResult(true);
        }
    }

    private sealed class InMemoryStepUpApprovalStore : IStepUpApprovalStore
    {
        private readonly Dictionary<string, StepUpApproval> _rows = new(StringComparer.Ordinal);
        public Task<bool> TryCreateAsync(StepUpApproval approval, CancellationToken ct)
        {
            if (_rows.Values.Any(r => r.IdempotencyScope == approval.IdempotencyScope && r.IdempotencyDigest == approval.IdempotencyDigest))
                return Task.FromResult(false);
            _rows[approval.Id] = approval;
            return Task.FromResult(true);
        }
        public Task<StepUpApproval?> GetAsync(string requestId, CancellationToken ct) => Task.FromResult(_rows.GetValueOrDefault(requestId));
        public Task<StepUpApproval?> FindByIdempotencyAsync(string scope, string digest, CancellationToken ct)
            => Task.FromResult(_rows.Values.FirstOrDefault(r => r.IdempotencyScope == scope && r.IdempotencyDigest == digest));
        public Task<IReadOnlyList<StepUpApproval>> ListPendingForDeviceAsync(string deviceId, DateTimeOffset now, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<StepUpApproval>>(_rows.Values.Where(r => r.DeviceId == deviceId && r.Status == "pending" && r.ExpiresAt > now).ToList());
        public Task<StepUpApproval?> TryTransitionAsync(StepUpApproval current, string newStatus, string? signaturesJson, DateTimeOffset now, CancellationToken ct)
        {
            if (!_rows.TryGetValue(current.Id, out var stored) || stored.Status != current.Status || stored.StateVersion != current.StateVersion)
                return Task.FromResult<StepUpApproval?>(null);
            stored.Status = newStatus;
            if (signaturesJson is not null) stored.SignaturesJson = signaturesJson;
            if (newStatus is "approved" or "rejected" or "expired") stored.DecidedAt = now;
            if (newStatus == "consumed") stored.ConsumedAt = now;
            stored.StateVersion++;
            return Task.FromResult<StepUpApproval?>(stored);
        }
    }

    private sealed class InMemoryUserStore : IUserStore
    {
        private readonly Dictionary<Guid, IUser> _users = new();
        public void Seed(IUser user) => _users[user.Id] = user;
        public Task<AZOAResult<IUser>> GetByIdAsync(Guid id, CancellationToken ct = default)
            => Task.FromResult(_users.TryGetValue(id, out var u) ? AZOAResult<IUser>.Success(u) : new AZOAResult<IUser>());
        public Task<AZOAResult<IEnumerable<IUser>>> GetAllAsync(CancellationToken ct = default)
            => Task.FromResult(AZOAResult<IEnumerable<IUser>>.Success(_users.Values.ToList()));
        public Task<AZOAResult<IUser>> UpsertAsync(IUser user, CancellationToken ct = default)
        {
            if (_users.Values.Any(u => u.Id != user.Id && (u.Email == user.Email || u.Username == user.Username)))
                return Task.FromResult(AZOAResult<IUser>.Failure("Duplicate user"));
            if (user.Id == Guid.Empty) user.Id = Guid.NewGuid();
            _users[user.Id] = user;
            return Task.FromResult(AZOAResult<IUser>.Success(user));
        }
        public Task<AZOAResult<IUser>> CreateIfAbsentAsync(IUser user, CancellationToken ct = default)
        {
            if (_users.TryGetValue(user.Id, out var existing))
                return Task.FromResult(AZOAResult<IUser>.Success(existing));
            var walletCollision = _users.Values.FirstOrDefault(u =>
                u.AuthWalletAddress == user.AuthWalletAddress && u.AuthWalletChainType == user.AuthWalletChainType);
            if (walletCollision is not null)
                return Task.FromResult(AZOAResult<IUser>.Success(walletCollision));
            _users[user.Id] = user;
            return Task.FromResult(AZOAResult<IUser>.Success(user));
        }
        public Task<AZOAResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default) => Task.FromResult(AZOAResult<bool>.Success(_users.Remove(id)));
        public Task<AZOAResult<IEnumerable<IUser>>> ListByOwnerTenantAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(AZOAResult<IEnumerable<IUser>>.Success(_users.Values.Where(u => u.OwnerTenantId == tenantId).ToList()));
        public Task<AZOAResult<IUser>> GetByTenantAndExternalUserAsync(Guid tenantId, string externalUserId, CancellationToken ct = default)
            => Task.FromResult(new AZOAResult<IUser> { Result = _users.Values.FirstOrDefault(u => u.OwnerTenantId == tenantId && u.ExternalUserId == externalUserId) });
        public Task<AZOAResult<IUser>> GetByAuthWalletAsync(string address, string chainType, CancellationToken ct = default)
            => Task.FromResult(new AZOAResult<IUser> { Result = _users.Values.FirstOrDefault(u => u.AuthWalletAddress == address && u.AuthWalletChainType == chainType) });
        public Task<AZOAResult<IUser>> TryUpdateAuthenticationAsync(IUser user, string? expectedAddress, string? expectedChain, Guid? expectedTenant, DateTime? expectedAuthNotBefore, CancellationToken ct = default)
        {
            _users[user.Id] = user;
            return Task.FromResult(AZOAResult<IUser>.Success(user));
        }
        public Task<AZOAResult<IUser>> TryClaimAuthenticationAsync(IUser user, string? expectedAddress, string? expectedChain, Guid expectedTenant, DateTime? expectedAuthNotBefore, WalletAuthClaimToken invite, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<AZOAResult<bool>> AdvanceAuthenticationWatermarkAsync(Guid userId, DateTime notBefore, CancellationToken ct = default)
            => Task.FromResult(AZOAResult<bool>.Success(true));
        public Task<AZOAResult<IUser>> TryAssignDappRoleAsync(Guid userId, string expectedRole, string role, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<AZOAResult<IUser>> TrySetActiveAsync(Guid userId, bool expectedActive, bool active, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<IUser>>> ListTenantPrincipalsPageAsync(int offset, int limit, string? search, CancellationToken ct = default)
            => Task.FromResult(AZOAResult<IReadOnlyList<IUser>>.Success([]));
    }

    private sealed class InMemoryOidcStore : IOidcStore
    {
        private readonly Dictionary<string, OidcClient> _clients = new(StringComparer.Ordinal);
        private readonly Dictionary<string, OidcPendingRequest> _pending = new(StringComparer.Ordinal);
        private readonly Dictionary<string, OidcAuthorizationCode> _codes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, OidcPairwiseSubject> _pairwise = new(StringComparer.Ordinal);
        private readonly Dictionary<string, OidcClientConsent> _consents = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TenantMembership> _memberships = new(StringComparer.Ordinal);
        private readonly Dictionary<string, OidcEmailProof> _emailProofs = new(StringComparer.Ordinal);
        private readonly HashSet<string> _retired = new(StringComparer.Ordinal);
        private readonly List<OidcSigningKey> _keys = [];

        public Task<OidcClient?> GetClientAsync(string clientId, CancellationToken ct) => Task.FromResult(_clients.GetValueOrDefault(clientId));
        public Task<IReadOnlyList<OidcClient>> ListClientsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OidcClient>>(_clients.Values.ToList());
        public Task<IReadOnlyList<OidcClient>> ListActiveClientsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OidcClient>>(_clients.Values.Where(c => c.Status == "active").ToList());
        public Task<IReadOnlyList<OidcClient>> ListClientsByTenantAsync(string tenantId, CancellationToken ct) => Task.FromResult<IReadOnlyList<OidcClient>>(_clients.Values.Where(c => c.TenantId == tenantId).ToList());
        public Task<bool> CreateClientAsync(OidcClient client, CancellationToken ct) => Task.FromResult(_clients.TryAdd(client.Id, client));
        public Task<bool> RetireClientAsync(string clientId, DateTimeOffset now, CancellationToken ct)
        {
            if (!_clients.TryGetValue(clientId, out var c) || c.Status != "active") return Task.FromResult(false);
            c.Status = "retired";
            c.RetiredAt = now;
            return Task.FromResult(true);
        }
        public Task<bool> IsRetiredAsync(string value, CancellationToken ct) => Task.FromResult(_retired.Contains(value));
        public Task AddRetiredAsync(string value, DateTimeOffset now, CancellationToken ct) { _retired.Add(value); return Task.CompletedTask; }
        public Task CreatePendingAsync(OidcPendingRequest request, CancellationToken ct) { _pending[request.Id] = request; return Task.CompletedTask; }
        public Task<OidcPendingRequest?> GetPendingAsync(string id, CancellationToken ct) => Task.FromResult(_pending.GetValueOrDefault(id));
        public Task<bool> TryDeletePendingAsync(string id, CancellationToken ct) => Task.FromResult(_pending.Remove(id));
        public Task<int> SweepExpiredPendingAsync(DateTimeOffset now, CancellationToken ct, int batchSize = 200, int maxBatches = 25) => Task.FromResult(0);
        public Task<bool> TryClaimSignupAsync(string id, CancellationToken ct)
        {
            if (!_pending.TryGetValue(id, out var p) || p.SignupClaimed) return Task.FromResult(false);
            p.SignupClaimed = true;
            return Task.FromResult(true);
        }
        public Task CreateCodeAsync(OidcAuthorizationCode code, CancellationToken ct) { _codes[code.Id] = code; return Task.CompletedTask; }
        public Task<OidcAuthorizationCode?> GetCodeAsync(string codeId, CancellationToken ct) => Task.FromResult(_codes.GetValueOrDefault(codeId));
        public Task<bool> TryConsumeCodeAsync(string codeId, DateTimeOffset now, CancellationToken ct)
        {
            if (!_codes.TryGetValue(codeId, out var c) || c.ConsumedAt is not null || c.ExpiresAt <= now) return Task.FromResult(false);
            c.ConsumedAt = now;
            return Task.FromResult(true);
        }
        public Task SetAccessJtiAsync(string codeId, string jti, CancellationToken ct) { if (_codes.TryGetValue(codeId, out var c)) c.AccessJti = jti; return Task.CompletedTask; }
        public Task RevokeCodeAsync(string codeId, DateTimeOffset now, CancellationToken ct) { if (_codes.TryGetValue(codeId, out var c)) c.RevokedAt ??= now; return Task.CompletedTask; }
        public Task<bool> IsAccessJtiRevokedAsync(string jti, CancellationToken ct)
        {
            var c = _codes.Values.FirstOrDefault(x => x.AccessJti == jti);
            return Task.FromResult(c is null || c.RevokedAt is not null);
        }
        public Task RevokeAccessForUserClientAsync(string userId, string clientId, DateTimeOffset now, CancellationToken ct)
        {
            foreach (var c in _codes.Values.Where(x => x.UserId == userId && x.ClientId == clientId)) c.RevokedAt ??= now;
            return Task.CompletedTask;
        }
        public Task<OidcPairwiseSubject> GetOrCreatePairwiseAsync(OidcPairwiseSubject candidate, CancellationToken ct)
        {
            if (_pairwise.TryGetValue(candidate.Id, out var existing)) return Task.FromResult(existing);
            _pairwise[candidate.Id] = candidate;
            return Task.FromResult(candidate);
        }
        public Task<OidcPairwiseSubject?> GetPairwiseBySubAsync(string clientId, string sub, CancellationToken ct)
            => Task.FromResult(_pairwise.Values.FirstOrDefault(p => p.ClientId == clientId && p.Sub == sub));
        public Task<OidcClientConsent?> GetConsentAsync(string userId, string clientId, CancellationToken ct)
            => Task.FromResult(_consents.GetValueOrDefault(OidcIds.Hash(userId, clientId)));
        public Task UpsertConsentAsync(OidcClientConsent consent, CancellationToken ct) { _consents[consent.Id] = consent; return Task.CompletedTask; }
        public Task RevokeConsentAsync(string userId, string clientId, DateTimeOffset now, CancellationToken ct)
        {
            if (_consents.TryGetValue(OidcIds.Hash(userId, clientId), out var c)) c.RevokedAt ??= now;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<OidcSigningKey>> ListKeysAsync(string purpose, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<OidcSigningKey>>(_keys.Where(k => k.Purpose == purpose && k.State != "retired").ToList());
        public Task CreateKeyAsync(OidcSigningKey key, CancellationToken ct) { _keys.Add(key); return Task.CompletedTask; }
        public Task<bool> TryTransitionKeyAsync(string kid, string from, string to, DateTimeOffset now, DateTimeOffset? retireAfter, CancellationToken ct) => Task.FromResult(true);
        public Task<OidcEmailProof?> GetEmailProofAsync(string userId, CancellationToken ct) => Task.FromResult(_emailProofs.GetValueOrDefault(userId));
        public Task UpsertEmailProofAsync(OidcEmailProof proof, CancellationToken ct) { _emailProofs[proof.Id] = proof; return Task.CompletedTask; }
        public Task<bool> TryClaimEmailProofAttemptAsync(string userId, long observed, CancellationToken ct) => Task.FromResult(true);
        public Task<TenantProfile?> GetProfileAsync(string tenantId, CancellationToken ct) => Task.FromResult<TenantProfile?>(null);
        public Task<TenantMembership?> GetMembershipAsync(string tenantId, string userId, CancellationToken ct)
            => Task.FromResult(_memberships.GetValueOrDefault(OidcIds.Hash(tenantId, userId)));
        public Task UpsertMembershipAsync(TenantMembership membership, CancellationToken ct) { _memberships[membership.Id] = membership; return Task.CompletedTask; }
        public Task<IReadOnlyList<TenantMembership>> ListMembershipsByUserAsync(string userId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<TenantMembership>>(_memberships.Values.Where(m => m.UserId == userId).ToList());
        public Task<IReadOnlyList<TenantMembership>> ListMembershipsByTenantAsync(string tenantId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<TenantMembership>>(_memberships.Values.Where(m => m.TenantId == tenantId).ToList());
    }
}
