using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Vendors.Abstractions;
using PlcMcp.Runtime.Governance;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

/// <summary>
/// Offline tests for the §9 repair-approval hash binding. As in JobApprovalHardeningTests, every
/// "human approval" here is produced by an in-memory RSA key pair plus a fake IdP callback. No test
/// opens a socket, starts a process, touches a PLC or contacts a real identity provider.
/// </summary>
public class EngineeringRepairApprovalBindingTests
{
    private const string ProjectName = "proj-conveyor-01";
    private const string Reviewer = "alice@example.com";
    private const string IdpToken = "fake-fixed-idp-token-12345";
    private const string IdpIssuer = "https://fake-idp.example.internal";
    private const string IdpClaims = "role=plc_safety_engineer";
    private const string Nonce = "nonce-0001";

    private static readonly DateTimeOffset BaseTime = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Issued = BaseTime.AddMinutes(-5);
    private static readonly DateTimeOffset Expires = BaseTime.AddMinutes(30);

    // Five distinct, provably 64-character lowercase hex digests.
    private static readonly string[] Digests =
    [
        Repeat("ab"), Repeat("cd"), Repeat("ef"), Repeat("be"), Repeat("ad"),
    ];

    private static readonly string SourceProjectDigest = Repeat("12");
    private static readonly string SourceProgramDigest = Repeat("34");
    private static readonly string CandidateDigest = Repeat("56");
    private static readonly string DiffDigest = Repeat("78");

    private static string Repeat(string pair) => string.Concat(Enumerable.Repeat(pair, 32));

    // --------------------------------------------------------------------------------------------
    // Canonicalization and digest normalization
    // --------------------------------------------------------------------------------------------

    [Fact]
    public void CanonicalPayload_IsLengthPrefixedAndMarksAbsentFields()
    {
        string payload = new EngineeringRepairCanonical.Builder("plc-mcp:test:v1")
            .Field("kept", "value")
            .Field("missing", (string?)null)
            .Field("count", 12)
            .Field("flag", true)
            .Build();

        Assert.StartsWith("domain(u8=15):plc-mcp:test:v1;", payload, StringComparison.Ordinal);
        Assert.Contains("kept(u8=5):value;", payload, StringComparison.Ordinal);
        Assert.Contains("missing=#absent;", payload, StringComparison.Ordinal);
        Assert.Contains("count(u8=2):12;", payload, StringComparison.Ordinal);
        Assert.Contains("flag(u8=4):true;", payload, StringComparison.Ordinal);
    }

    [Fact]
    public void CanonicalPayload_IsInjectiveAgainstSeparatorShifting()
    {
        // A naive "a|b|c" join lets these field sets collide. Byte-length prefixes must prevent it.
        string first = new EngineeringRepairCanonical.Builder("plc-mcp:test:v1").Field("x", "a|b").Field("y", "c").Build();
        string second = new EngineeringRepairCanonical.Builder("plc-mcp:test:v1").Field("x", "a").Field("y", "b|c").Build();
        string forgedBoundary = new EngineeringRepairCanonical.Builder("plc-mcp:test:v1").Field("x", "a;domain(u8=4):evil").Build();

        Assert.NotEqual(first, second);
        Assert.NotEqual(EngineeringRepairHashing.ComputeContentSha256(first), EngineeringRepairHashing.ComputeContentSha256(second));
        Assert.NotEqual(first, forgedBoundary);
    }

    [Fact]
    public void CanonicalBuilder_RejectsAmbiguousNamesAndEnforcesItsByteBudget()
    {
        EngineeringRepairCanonical.Builder builder = new("plc-mcp:test:v1");
        Assert.Throws<ArgumentException>(() => builder.Field("bad=name", "v"));
        Assert.Throws<ArgumentException>(() => builder.Field("bad:name", "v"));
        Assert.Throws<ArgumentException>(() => builder.Field("bad(name", "v"));
        Assert.Throws<ArgumentException>(() => builder.Field("bad;name", "v"));
        Assert.Throws<ArgumentException>(() => builder.Field(" ", "v"));
        Assert.Throws<ArgumentException>(() => new EngineeringRepairCanonical.Builder(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EngineeringRepairCanonical.Builder("plc-mcp:test:v1", maxBytes: 0));

        EngineeringRepairCanonical.Builder tight = new("plc-mcp:test:v1", maxBytes: 64);
        EngineeringRepairApprovalBindingException error = Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => tight.Field("blob", new string('a', 200)));
        Assert.Equal(EngineeringRepairApprovalCodes.CanonicalBudgetExceeded, error.Code);
    }

    [Fact]
    public void NormalizeSha256_AcceptsUppercaseAndStoresLowercase()
    {
        Assert.Equal(Digests[0], EngineeringRepairHashing.NormalizeSha256(Digests[0].ToUpperInvariant(), "candidate"));
        Assert.True(EngineeringRepairHashing.IsNormalizedSha256(Digests[0]));
        Assert.False(EngineeringRepairHashing.IsNormalizedSha256(Digests[0].ToUpperInvariant()));
    }

    [Fact]
    public void NormalizeSha256_RejectsAnythingThatIsNotADigest()
    {
        string[] invalid =
        [
            null!,
            string.Empty,
            "   ",
            new string('1', 63),
            new string('1', 65),
            new string('g', 64),
            " " + new string('1', 63),
            Repeat("12") + "zz",
        ];

        foreach (string value in invalid)
        {
            EngineeringRepairApprovalBindingException error = Assert.Throws<EngineeringRepairApprovalBindingException>(
                () => EngineeringRepairHashing.NormalizeSha256(value, "candidate"));
            Assert.Equal(EngineeringRepairApprovalCodes.InvalidDigestFormat, error.Code);
        }
    }

    [Fact]
    public void ContentHash_RejectsOversizedAndEmptyInput()
    {
        Assert.Equal(EngineeringRepairApprovalCodes.HashInputBudgetExceeded, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => EngineeringRepairHashing.ComputeContentSha256(new string('a', EngineeringRepairCanonical.MaxContentHashInputBytes + 1))).Code);
        Assert.Equal(EngineeringRepairApprovalCodes.HashInputBudgetExceeded, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => EngineeringRepairHashing.ComputeContentSha256(string.Empty)).Code);
    }

    // --------------------------------------------------------------------------------------------
    // Exact target fingerprint
    // --------------------------------------------------------------------------------------------

    [Fact]
    public void TargetFingerprint_IsDeterministicAndRoundTripsTheWorkflowTarget()
    {
        EngineeringTarget target = new(PlcVendor.Keyence, "KV-800", "KV-880", "KV STUDIO", "10.7.2", "1.3.0");
        EngineeringRepairTargetFingerprint fingerprint = EngineeringRepairTargetFingerprint.From(target);

        Assert.Equal(target, fingerprint.ToTarget());
        Assert.Equal(fingerprint.TargetSha256, EngineeringRepairTargetFingerprint.From(target).TargetSha256);
        Assert.True(EngineeringRepairHashing.IsNormalizedSha256(fingerprint.TargetSha256));
    }

    [Theory]
    [InlineData(PlcVendor.Inovance, "KV-800", "KV-880", "KV STUDIO", "10.7.2", "1.3.0")]
    [InlineData(PlcVendor.Keyence, "KV-1000", "KV-880", "KV STUDIO", "10.7.2", "1.3.0")]
    [InlineData(PlcVendor.Keyence, "KV-800", "KV-N14AS", "KV STUDIO", "10.7.2", "1.3.0")]
    [InlineData(PlcVendor.Keyence, "KV-800", "KV-880", "KV Builder", "10.7.2", "1.3.0")]
    [InlineData(PlcVendor.Keyence, "KV-800", "KV-880", "KV STUDIO", "10.7.3", "1.3.0")]
    [InlineData(PlcVendor.Keyence, "KV-800", "KV-880", "KV STUDIO", "10.7.2", "1.4.0")]
    [InlineData(PlcVendor.Keyence, "KV-800", "KV-880", "KV STUDIO", "10.7.2", null)]
    public void TargetFingerprint_ChangesWhenAnyTargetComponentChanges(
        PlcVendor vendor, string productLine, string cpuModel, string ideName, string ideVersion, string? runtimeVersion)
    {
        EngineeringRepairTargetFingerprint variant = EngineeringRepairTargetFingerprint.Create(
            vendor, productLine, cpuModel, ideName, ideVersion, runtimeVersion);

        Assert.NotEqual(ApprovedTarget().TargetSha256, variant.TargetSha256);
        Assert.NotEqual(ApprovedTarget().Canonical, variant.Canonical);
    }

    [Fact]
    public void TargetFingerprint_RejectsUnboundedOrControlCharacters()
    {
        string[][] invalid =
        [
            [string.Empty, "KV-880", "KV STUDIO", "10.7.2"],
            ["KV-800", "KV-880", "KV STUDIO", " "],
            ["KV-800", "KV-880", "KV\tSTUDIO", "10.7.2"],
            ["KV-800", new string('c', 129), "KV STUDIO", "10.7.2"],
            ["KV-800", "KV-880", "KV STUDIO", new string('v', 129)],
        ];

        foreach (string[] parts in invalid)
        {
            EngineeringRepairApprovalBindingException error = Assert.Throws<EngineeringRepairApprovalBindingException>(
                () => EngineeringRepairTargetFingerprint.Create(PlcVendor.Keyence, parts[0], parts[1], parts[2], parts[3]));
            Assert.Equal(EngineeringRepairApprovalCodes.InvalidTarget, error.Code);
        }
    }

    [Fact]
    public void TargetFingerprint_RejectsAnUndefinedVendor()
    {
        Assert.Equal(EngineeringRepairApprovalCodes.InvalidTarget, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => EngineeringRepairTargetFingerprint.Create((PlcVendor)9999, "KV-800", "KV-880", "KV STUDIO", "10.7.2")).Code);
    }

    // --------------------------------------------------------------------------------------------
    // Binding construction
    // --------------------------------------------------------------------------------------------

    [Fact]
    public void Create_ContentAddressesEveryBoundField()
    {
        EngineeringRepairApprovalBinding binding = Binding();

        Assert.True(EngineeringRepairHashing.IsNormalizedSha256(binding.BindingSha256));
        Assert.Contains($"projectId(u8={ProjectName.Length}):{ProjectName};", binding.CanonicalPayload, StringComparison.Ordinal);
        Assert.Contains("candidateProgramSha256(u8=64):", binding.CanonicalPayload, StringComparison.Ordinal);
        Assert.Contains("repairRound(u8=1):1;", binding.CanonicalPayload, StringComparison.Ordinal);
        Assert.Contains("maxRepairRounds(u8=1):3;", binding.CanonicalPayload, StringComparison.Ordinal);
        Assert.Equal(EngineeringRepairHashing.ComputeContentSha256(binding.CanonicalPayload), binding.BindingSha256);
    }

    [Fact]
    public void Create_RebuildingTheSameScopeReproducesTheSameDigest()
    {
        Assert.Equal(Binding().BindingSha256, Binding().BindingSha256);
        Assert.Equal(Binding(), Binding());
    }

    [Fact]
    public void Create_ChangingAnyBoundFieldChangesTheDigest()
    {
        EngineeringRepairApprovalBinding baseline = Binding();

        Assert.NotEqual(baseline.BindingSha256, Binding(projectId: "proj-other").BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(target: ApprovedTarget(PlcVendor.Inovance)).BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(sourceProject: Digests[0]).BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(sourceProgram: Digests[1]).BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(candidate: Digests[2]).BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(diff: Digests[3]).BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(round: 2, maxRounds: 2).BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(maxRounds: 2).BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(approvalId: "apr-repair-0002").BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(reviewer: "bob@example.com").BindingSha256);
        Assert.NotEqual(baseline.BindingSha256, Binding(expiresAt: Expires.AddMinutes(1)).BindingSha256);
    }

    [Fact]
    public void Create_StoresDigestsNormalizedToLowercase()
    {
        EngineeringRepairApprovalBinding binding = Binding(
            sourceProject: SourceProjectDigest.ToUpperInvariant(),
            sourceProgram: SourceProgramDigest.ToUpperInvariant(),
            candidate: CandidateDigest.ToUpperInvariant(),
            diff: DiffDigest.ToUpperInvariant());

        Assert.Equal(SourceProjectDigest, binding.SourceProjectSha256);
        Assert.Equal(SourceProgramDigest, binding.SourceProgramSha256);
        Assert.Equal(CandidateDigest, binding.CandidateProgramSha256);
        Assert.Equal(DiffDigest, binding.DiffSha256);
    }

    [Fact]
    public void Create_EnforcesTheThreeRoundCeilingInheritedFromBuildRepairAgent()
    {
        Assert.Equal(3, EngineeringRepairApprovalBinding.MaxRepairRoundsCeiling);
        Assert.Equal(BuildRepairAgentOptions.MaximumAllowedRepairRounds, EngineeringRepairApprovalBinding.MaxRepairRoundsCeiling);

        Assert.Equal(EngineeringRepairApprovalCodes.InvalidRound, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => Binding(round: 1, maxRounds: 4)).Code);
        Assert.Equal(EngineeringRepairApprovalCodes.InvalidRound, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => Binding(round: 4, maxRounds: 4)).Code);
        Assert.Equal(EngineeringRepairApprovalCodes.InvalidRound, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => Binding(round: 0)).Code);
        Assert.Equal(EngineeringRepairApprovalCodes.InvalidRound, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => Binding(round: 3, maxRounds: 2)).Code);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(60 * 25)]
    public void Create_RejectsAnInvalidValidityWindow(int lifetimeMinutes)
    {
        EngineeringRepairApprovalBindingException error = Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => Binding(issuedAt: BaseTime, expiresAt: BaseTime.AddMinutes(lifetimeMinutes)));

        Assert.Equal(EngineeringRepairApprovalCodes.InvalidLifetime, error.Code);
    }

    [Theory]
    [InlineData("self")]
    [InlineData("self-minted")]
    [InlineData("local")]
    [InlineData("localhost")]
    [InlineData("system")]
    [InlineData("auto")]
    [InlineData("anonymous")]
    [InlineData("client")]
    [InlineData("client_bool")]
    [InlineData("mcp-client")]
    [InlineData("true")]
    [InlineData("model")]
    [InlineData("llm")]
    [InlineData("agent")]
    [InlineData("pipeline")]
    [InlineData("PlcRuntimeService")]
    public void Create_RejectsANonHumanReviewerIdentity(string reviewer)
    {
        EngineeringRepairApprovalBindingException error = Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => Binding(reviewer: reviewer));

        Assert.Equal(EngineeringRepairApprovalCodes.ReviewerSelfMinted, error.Code);
    }

    [Fact]
    public void Create_RejectsMalformedDigestsAndIdentifiersInsteadOfCoercingThem()
    {
        Assert.Equal(EngineeringRepairApprovalCodes.InvalidDigestFormat, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => Binding(candidate: "not-a-sha256")).Code);
        Assert.Equal(EngineeringRepairApprovalCodes.InvalidDigestFormat, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => Binding(diff: new string('1', 63))).Code);

        foreach (string projectId in new[] { string.Empty, "   ", "bad\nid", new string('p', 129) })
        {
            Assert.Equal(EngineeringRepairApprovalCodes.InvalidIdentifier, Assert.Throws<EngineeringRepairApprovalBindingException>(
                () => Binding(projectId: projectId)).Code);
        }

        Assert.Equal(EngineeringRepairApprovalCodes.InvalidIdentifier, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => Binding(approvalId: new string('a', 129))).Code);
    }

    [Fact]
    public void Binding_HasNoSettableMembersSoItCannotBeQuietlyRepointed()
    {
        PropertyInfo[] settable = typeof(EngineeringRepairApprovalBinding)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetSetMethod(nonPublic: true) is not null)
            .ToArray();

        Assert.Empty(settable);
    }

    [Fact]
    public async Task BindingReconstitutedWithAStaleDigest_IsRejected()
    {
        // The public factory always re-addresses the digest, so a stale digest is only reachable by
        // bypassing it. The self-consistency re-check must still refuse such a binding.
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding original = Binding();
        EngineeringRepairApprovalBinding stale = Binding(candidate: Digests[4]);

        EngineeringRepairApprovalBinding forged = RebuildWithStaleDigest(original, stale);
        Assert.NotEqual(forged.CandidateProgramSha256, Digests[4]);
        Assert.Equal(stale.BindingSha256, forged.BindingSha256);

        EngineeringRepairApprovalDecision decision = await harness.Verifier.VerifyAndConsumeAsync(
            forged, Facts(forged), ApprovedFor(harness, forged), BaseTime);

        AssertDenied(decision, EngineeringRepairApprovalCodes.ApprovalDigestMismatch);
        Assert.Contains("does not match the binding contents", decision.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Produces a binding whose contents are the real ones but whose content address was carried over
    /// from a different scope. Reflection only; this path exists to prove the verifier does not simply
    /// trust a supplied digest.
    /// </summary>
    private static EngineeringRepairApprovalBinding RebuildWithStaleDigest(
        EngineeringRepairApprovalBinding contents, EngineeringRepairApprovalBinding staleDigest)
    {
        ConstructorInfo? factory = typeof(EngineeringRepairApprovalBinding)
            .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(ctor => ctor.GetParameters().Length == 12);
        Assert.NotNull(factory);

        object?[] arguments =
        [
            contents.ProjectId,
            contents.Target,
            contents.SourceProjectSha256,
            contents.SourceProgramSha256,
            contents.CandidateProgramSha256,
            contents.DiffSha256,
            contents.RepairRound,
            contents.MaxRepairRounds,
            contents.ApprovalId,
            contents.Reviewer,
            contents.IssuedAt,
            contents.ExpiresAt,
        ];
        EngineeringRepairApprovalBinding rebuilt = (EngineeringRepairApprovalBinding)factory!.Invoke(arguments);

        FieldInfo digestField = typeof(EngineeringRepairApprovalBinding)
            .GetField("<BindingSha256>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!;
        digestField.SetValue(rebuilt, staleDigest.BindingSha256);
        return rebuilt;
    }

    // --------------------------------------------------------------------------------------------
    // Digest agreement with what the build workflow persists
    // --------------------------------------------------------------------------------------------

    private static EngineeringProject ProjectModel(string projectId = ProjectName) => new()
    {
        SchemaVersion = "1.0",
        ProjectId = projectId,
        Name = "Conveyor",
        Vendor = PlcVendor.Keyence,
        ProductLine = "KV-800",
        CpuModel = "KV-880",
        EngineeringSoftware = new EngineeringSoftware("KV STUDIO", "10.7.2"),
    };

    private static LadderProgram Ladder(bool timed) => new()
    {
        SchemaVersion = "1.0",
        ProgramId = "prog-1",
        Networks =
        [
            new LadderNetwork
            {
                Id = "net-1",
                Nodes =
                [
                    new LadderNode { Id = "n1", Kind = LadderElementKind.NormallyOpenContact, Variable = "Start" },
                    new LadderNode
                    {
                        Id = "n2",
                        Kind = timed ? LadderElementKind.TimerOn : LadderElementKind.OutputCoil,
                        Variable = timed ? "Ton1.Q" : "Run",
                        Parameters = timed ? new Dictionary<string, string> { ["presetMs"] = "1500" } : new Dictionary<string, string>(),
                    },
                ],
            },
        ],
    };

    private static BuildRepairDiff RepairDiff(LadderProgram source, LadderProgram candidate, int round = 1)
    {
        string beforeJson = EngineeringJson.Serialize(source);
        string afterJson = EngineeringJson.Serialize(candidate);
        return new BuildRepairDiff(
            round, "Move the start latch into a timer", IsSemanticChange: true,
            beforeJson, afterJson,
            $"--- before/program.json\n+++ after/program.json\n-{beforeJson}\n+{afterJson}",
            Applied: false, ValidationPassed: true, ApprovalRequired: true);
    }

    [Fact]
    public void ProgramAndProjectDigests_MatchTheWorkflowHashingConvention()
    {
        LadderProgram program = Ladder(timed: false);
        EngineeringProject project = ProjectModel();

        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(EngineeringJson.Serialize(program)))).ToLowerInvariant(),
            EngineeringRepairHashing.ComputeProgramSha256(program));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(EngineeringJson.Serialize(project)))).ToLowerInvariant(),
            EngineeringRepairHashing.ComputeProjectSha256(project));
        Assert.NotEqual(
            EngineeringRepairHashing.ComputeProgramSha256(program),
            EngineeringRepairHashing.ComputeProgramSha256(Ladder(timed: true)));
    }

    [Fact]
    public void DiffDigest_CoversReviewedContent()
    {
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        BuildRepairDiff baseline = RepairDiff(source, candidate);
        string digest = EngineeringRepairHashing.ComputeDiffSha256(baseline);

        Assert.NotEqual(digest, EngineeringRepairHashing.ComputeDiffSha256(baseline with { RepairRound = 2 }));
        Assert.NotEqual(digest, EngineeringRepairHashing.ComputeDiffSha256(baseline with { IsSemanticChange = false }));
        Assert.NotEqual(digest, EngineeringRepairHashing.ComputeDiffSha256(baseline with { DiffText = "tampered" }));
        Assert.NotEqual(digest, EngineeringRepairHashing.ComputeDiffSha256(baseline with { BeforeJson = "tampered" }));
        Assert.NotEqual(digest, EngineeringRepairHashing.ComputeDiffSha256(baseline with { AfterJson = "tampered" }));
        Assert.NotEqual(digest, EngineeringRepairHashing.ComputeDiffSha256(baseline with { Summary = "rewritten" }));
        Assert.NotEqual(digest, EngineeringRepairHashing.ComputeDiffSha256(baseline with { ApprovalRequired = false }));
    }

    [Fact]
    public void DiffDigest_IsStableAcrossTheAppliedFlipBuildRepairAgentPerformsAfterApproval()
    {
        // BuildRepairAgent calls the approve delegate with Applied=false and ValidationPassed=true,
        // then stores the same diff in BuildRepairResult.Diffs with Applied=true. If either lifecycle
        // flag entered the digest, every bound approval would break between approval and persistence.
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        BuildRepairDiff atApprovalTime = RepairDiff(source, candidate);
        BuildRepairDiff atPersistenceTime = atApprovalTime with { Applied = true, ValidationPassed = true };

        Assert.False(atApprovalTime.Applied);
        Assert.True(atPersistenceTime.Applied);
        Assert.Equal(
            EngineeringRepairHashing.ComputeDiffSha256(atApprovalTime),
            EngineeringRepairHashing.ComputeDiffSha256(atPersistenceTime));

        // A rejected/unvalidated diff that was never applied must still hash identically: the digest is
        // about what the engineer reviewed, not about what the agent decided to do afterwards.
        Assert.Equal(
            EngineeringRepairHashing.ComputeDiffSha256(atApprovalTime),
            EngineeringRepairHashing.ComputeDiffSha256(atApprovalTime with { ValidationPassed = false }));
    }

    [Fact]
    public async Task BindingSurvivesAppliedFlipBetweenApprovalAndResultPersistence()
    {
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        EngineeringTarget target = ApprovedTarget().ToTarget();
        EngineeringProject project = ProjectModel();

        // Observe exactly what the approve delegate receives.
        BuildRepairDiff reviewed = RepairDiff(source, candidate);
        EngineeringRepairApprovalBinding binding = EngineeringRepairApprovalBinding.CreateForRepair(
            project, source, candidate, reviewed, target, 3, "apr-repair-0001", Reviewer, Issued, Expires);

        Harness harness = CreateHarness();
        ApprovalBinding approval = ApprovedFor(harness, binding);
        Assert.True((await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), approval, BaseTime)).IsAuthorized);

        // Now re-observe from the diff as it appears in BuildRepairResult.Diffs / the persisted job response.
        EngineeringRepairApprovalFacts persisted = EngineeringRepairApprovalFacts.Observe(
            project, source, candidate, reviewed with { Applied = true }, target, 3);

        Assert.Equal(binding.DiffSha256, persisted.DiffSha256);

        // A binding rebuilt from the persisted form of the same diff is byte-identical, so the same
        // approval still authorizes it.
        EngineeringRepairApprovalBinding rebuilt = EngineeringRepairApprovalBinding.CreateForRepair(
            project, source, candidate, reviewed with { Applied = true }, target, 3,
            "apr-repair-0001", Reviewer, Issued, Expires);
        Assert.Equal(binding.BindingSha256, rebuilt.BindingSha256);
        Harness second = CreateHarness();
        Assert.True((await second.Verifier.VerifyAndConsumeAsync(
            rebuilt, persisted, ApprovedFor(second, rebuilt), BaseTime)).IsAuthorized);
    }

    [Fact]
    public void DiffRecordDigest_SeparatesLifecycleStateWithoutTouchingTheApprovalDigest()
    {
        // Two-address scheme: record identity may distinguish reviewed vs applied snapshots, while the
        // approval digest stays pinned to reviewed content.
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        BuildRepairDiff reviewed = RepairDiff(source, candidate);
        BuildRepairDiff applied = reviewed with { Applied = true };

        Assert.NotEqual(
            EngineeringRepairHashing.ComputeDiffRecordSha256(reviewed),
            EngineeringRepairHashing.ComputeDiffRecordSha256(applied));
        Assert.NotEqual(
            EngineeringRepairHashing.ComputeDiffRecordSha256(reviewed),
            EngineeringRepairHashing.ComputeDiffRecordSha256(reviewed with { ValidationPassed = false }));

        // ...while the approval-facing digest is unchanged, and each record digest is derived from it.
        Assert.Equal(
            EngineeringRepairHashing.ComputeDiffSha256(reviewed),
            EngineeringRepairHashing.ComputeDiffSha256(applied));
        Assert.True(EngineeringRepairHashing.IsNormalizedSha256(EngineeringRepairHashing.ComputeDiffRecordSha256(reviewed)));

        // Distinct reviewed content still yields distinct record digests.
        Assert.NotEqual(
            EngineeringRepairHashing.ComputeDiffRecordSha256(reviewed),
            EngineeringRepairHashing.ComputeDiffRecordSha256(reviewed with { Summary = "rewritten" }));
    }

    [Fact]
    public void DiffDigest_UsesEngineeringJsonSerializeConvention()
    {
        // Same hashing idiom as AutoShopWriteRegister.ComputeOperationDigest and the workflow's source
        // hash: EngineeringJson.Serialize over an anonymous projection, then lowercase SHA-256 hex.
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        BuildRepairDiff diff = RepairDiff(source, candidate);

        string expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            EngineeringJson.Serialize(new
            {
                scheme = EngineeringRepairHashing.DiffDigestScheme,
                repairRound = diff.RepairRound,
                summary = diff.Summary,
                isSemanticChange = diff.IsSemanticChange,
                beforeJson = diff.BeforeJson,
                afterJson = diff.AfterJson,
                diffText = diff.DiffText,
                approvalRequired = diff.ApprovalRequired,
            })))).ToLowerInvariant();

        Assert.Equal(expected, EngineeringRepairHashing.ComputeDiffSha256(diff));
        Assert.Equal(64, expected.Length);
        Assert.True(EngineeringRepairHashing.IsNormalizedSha256(expected));
    }

    [Fact]
    public void ContentDigest_RejectsUnpairedSurrogatesThatEncodingUtf8WouldCollide()
    {
        // The defect this guards: Encoding.UTF8 substitutes every illegal sequence with EF BF BD, so these
        // four different strings all hash to one digest, and an approval for one would cover all of them.
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("\uD800"))),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("\uDC00"))));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("a\uD800b"))),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("a\uDC00b"))));

        foreach (string hostile in new[] { "\uD800", "\uDC00", "a\uD800b", "tail\uDC00", "\uD83DX" })
        {
            EngineeringRepairApprovalBindingException error = Assert.Throws<EngineeringRepairApprovalBindingException>(
                () => EngineeringRepairHashing.ComputeContentSha256(hostile));
            Assert.Equal(EngineeringRepairApprovalCodes.InvalidUnicode, error.Code);
        }
    }

    [Fact]
    public void StrictEncoder_IsTheUtf8EncodingWithoutBOMThatThrowsOnInvalidBytes()
    {
        // The exact encoder root asked for, pinned so a future edit cannot silently relax it.
        Assert.False(EngineeringRepairCanonical.StrictUtf8.GetPreamble().Length > 0);
        Assert.Throws<EncoderFallbackException>(() => EngineeringRepairCanonical.StrictUtf8.GetBytes("\uD800"));
        Assert.Equal("2A2A", Convert.ToHexString(EngineeringRepairCanonical.StrictUtf8.GetBytes("**")));
        // Paired surrogates are valid and must still hash, so this is not a blanket non-ASCII ban.
        Assert.Equal("F09F9880", Convert.ToHexString(EngineeringRepairCanonical.StrictUtf8.GetBytes("\uD83D\uDE00")));
        Assert.Equal(4, EngineeringRepairCanonical.Utf8ByteLength("\uD83D\uDE00", "emoji"));
        Assert.Equal(3, Encoding.UTF8.GetByteCount("\uD800")); // the lossy count this module refuses to use
    }

    [Fact]
    public void CanonicalBuilder_RejectsUnpairedSurrogateInFieldValue()
    {
        EngineeringRepairApprovalBindingException error = Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => new EngineeringRepairCanonical.Builder("plc-mcp:test-canonical:v1")
                .Field("domain", "plc-mcp:test-canonical:v1")
                .Field("cpuModel", "S7-1200\uD800")
                .Build());

        Assert.Equal(EngineeringRepairApprovalCodes.InvalidUnicode, error.Code);
    }

    [Fact]
    public void DiffDigest_TwoLoneSurrogateVariants_CannotShareADigest()
    {
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);

        // Before the guard these two diffs serialized to identical ASCII JSON ("\uFFFDx") and hashed equal,
        // which is how an approval for one candidate would have authorized a different one.
        BuildRepairDiff high = RepairDiff(source, candidate) with { DiffText = "\uD800x" };
        BuildRepairDiff low = RepairDiff(source, candidate) with { DiffText = "\uDC00x" };

        Assert.Equal(
            EngineeringJson.Serialize(high.DiffText),
            EngineeringJson.Serialize(low.DiffText));

        EngineeringRepairApprovalBindingException highError = Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => EngineeringRepairHashing.ComputeDiffSha256(high));
        EngineeringRepairApprovalBindingException lowError = Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => EngineeringRepairHashing.ComputeDiffSha256(low));
        Assert.Equal(EngineeringRepairApprovalCodes.InvalidUnicode, highError.Code);
        Assert.Equal(EngineeringRepairApprovalCodes.InvalidUnicode, lowError.Code);
    }

    [Fact]
    public void DiffRecordDigest_AlsoRefusesLossyReviewedContent()
    {
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        BuildRepairDiff hostile = RepairDiff(source, candidate) with { Summary = "ok\uFFFD" };

        Assert.Equal(
            EngineeringRepairApprovalCodes.InvalidUnicode,
            Assert.Throws<EngineeringRepairApprovalBindingException>(
                () => EngineeringRepairHashing.ComputeDiffRecordSha256(hostile)).Code);
    }

    [Fact]
    public void TargetFingerprint_AndDigests_StillAcceptRealNonAsciiText()
    {
        // Guard must not degrade into a non-ASCII ban: vendor names carry CJK text and astral characters.
        EngineeringRepairTargetFingerprint plain = EngineeringRepairTargetFingerprint.Create(
            PlcVendor.Siemens, "SIMATIC-西门子", "S7-1200 \uD83D\uDE00", "TIA-Portal", "V17", "runtime-1");

        Assert.True(EngineeringRepairHashing.IsNormalizedSha256(plain.TargetSha256));
        Assert.Contains("西门子", plain.Canonical, StringComparison.Ordinal);

        // A different astral pair is a different fingerprint, not the same one after folding.
        EngineeringRepairTargetFingerprint other = EngineeringRepairTargetFingerprint.Create(
            PlcVendor.Siemens, "SIMATIC-西门子", "S7-1200 \uD83D\uDE01", "TIA-Portal", "V17", "runtime-1");
        Assert.NotEqual(plain.TargetSha256, other.TargetSha256);

        // The same fingerprint with a lone surrogate is refused instead of silently folding.
        Assert.Equal(
            EngineeringRepairApprovalCodes.InvalidUnicode,
            Assert.Throws<EngineeringRepairApprovalBindingException>(() => EngineeringRepairTargetFingerprint.Create(
                PlcVendor.Siemens, "SIMATIC-西门子", "S7-1200\uD800", "TIA-Portal", "V17", "runtime-1")).Code);
    }

    [Fact]
    public void ApprovalBindingProjection_RejectsUnpairedSurrogateInAttestationText()
    {
        EngineeringRepairApprovalBinding binding = EngineeringRepairApprovalBinding.CreateForRepair(
            ProjectModel(), Ladder(timed: false), Ladder(timed: true),
            RepairDiff(Ladder(timed: false), Ladder(timed: true)), ApprovedTarget().ToTarget(),
            3, "apr-repair-0001", Reviewer, Issued, Expires);

        Assert.Equal(
            EngineeringRepairApprovalCodes.InvalidUnicode,
            Assert.Throws<EngineeringRepairApprovalBindingException>(() => binding.ToApprovalBindingProjection(
                Nonce,
                "sig\uD800",
                IdentityClaims())).Code);

        Assert.Equal(
            EngineeringRepairApprovalCodes.InvalidUnicode,
            Assert.Throws<EngineeringRepairApprovalBindingException>(() => binding.ToApprovalBindingProjection(
                "nonce\uDC00",
                "sig",
                IdentityClaims())).Code);

        // A clean projection still works.
        Assert.Equal(
            binding.BindingSha256,
            binding.ToApprovalBindingProjection(Nonce, "sig", IdentityClaims()).ProjectHash);
    }

    [Fact]
    public async Task LossyProgramText_IsDeniedAndTheCleanPathStillAuthorizes()
    {
        LadderProgram source = Ladder(timed: false);
        EngineeringTarget target = ApprovedTarget().ToTarget();
        EngineeringProject project = ProjectModel();

        // Two programs that differ only in the shape of a broken surrogate serialize to identical JSON, so
        // a digest over that text would not identify either one. Both are denied instead.
        LadderProgram loneSurrogate = ProgramWithId("prog-1\uD800");
        LadderProgram literalReplacement = ProgramWithId("prog-1\uFFFD");
        Assert.Equal(EngineeringJson.Serialize(loneSurrogate), EngineeringJson.Serialize(literalReplacement));

        Assert.Equal(
            EngineeringRepairApprovalCodes.InvalidUnicode,
            Assert.Throws<EngineeringRepairApprovalBindingException>(
                () => EngineeringRepairHashing.ComputeProgramSha256(loneSurrogate)).Code);
        Assert.Equal(
            EngineeringRepairApprovalCodes.InvalidUnicode,
            Assert.Throws<EngineeringRepairApprovalBindingException>(
                () => EngineeringRepairHashing.ComputeProgramSha256(literalReplacement)).Code);
        Assert.Equal(
            EngineeringRepairApprovalCodes.InvalidUnicode,
            Assert.Throws<EngineeringRepairApprovalBindingException>(() => EngineeringRepairApprovalBinding.CreateForRepair(
                project, source, literalReplacement, RepairDiff(source, literalReplacement), target,
                3, "apr-repair-0001", Reviewer, Issued, Expires)).Code);

        // The guard removes no legitimate authorization path.
        Harness harness = CreateHarness();
        LadderProgram candidate = Ladder(timed: true);
        EngineeringRepairApprovalBinding clean = EngineeringRepairApprovalBinding.CreateForRepair(
            project, source, candidate, RepairDiff(source, candidate), target,
            3, "apr-repair-0002", Reviewer, Issued, Expires);
        Assert.True((await harness.Verifier.VerifyAndConsumeAsync(
            clean, Facts(clean), ApprovedFor(harness, clean), BaseTime)).IsAuthorized);
    }

    private static LadderProgram ProgramWithId(string programId) => new()
    {
        SchemaVersion = "1.0",
        ProgramId = programId,
        Networks =
        [
            new LadderNetwork
            {
                Id = "net-1",
                Nodes = [new LadderNode { Id = "n1", Kind = LadderElementKind.NormallyOpenContact, Variable = "Start" }],
            },
        ],
    };

    [Fact]
    public async Task CreateForRepairAndObserve_AgreeForOneRepairAndDenyARelabelledRound()
    {
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        EngineeringTarget target = ApprovedTarget().ToTarget();
        BuildRepairDiff diff = RepairDiff(source, candidate);
        EngineeringProject project = ProjectModel();

        EngineeringRepairApprovalBinding binding = EngineeringRepairApprovalBinding.CreateForRepair(
            project, source, candidate, diff, target, 3, "apr-repair-0001", Reviewer, Issued, Expires);
        EngineeringRepairApprovalFacts facts = EngineeringRepairApprovalFacts.Observe(project, source, candidate, diff, target, 3);

        Assert.Equal(EngineeringRepairHashing.ComputeProjectSha256(project), binding.SourceProjectSha256);
        Assert.Equal(EngineeringRepairHashing.ComputeProgramSha256(source), binding.SourceProgramSha256);
        Assert.Equal(EngineeringRepairHashing.ComputeProgramSha256(candidate), binding.CandidateProgramSha256);
        Assert.Equal(EngineeringRepairHashing.ComputeDiffSha256(diff), binding.DiffSha256);

        Harness harness = CreateHarness();
        ApprovalBinding approval = ApprovedFor(harness, binding);
        Assert.True((await harness.Verifier.VerifyAndConsumeAsync(binding, facts, approval, BaseTime)).IsAuthorized);

        // The engineer reviewed round 1. Presenting the same repair as round 2 is refused, and the
        // re-labelled diff also carries a different digest.
        EngineeringRepairApprovalFacts relabelled = EngineeringRepairApprovalFacts.Observe(
            project, source, candidate, RepairDiff(source, candidate, round: 2), target, 3);
        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, relabelled, approval, BaseTime),
            EngineeringRepairApprovalCodes.DiffHashMismatch);
    }

    [Fact]
    public void CreateForRepair_RejectsADiffBeyondTheRoundCeiling()
    {
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);

        Assert.Equal(EngineeringRepairApprovalCodes.InvalidRound, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => EngineeringRepairApprovalBinding.CreateForRepair(
                ProjectModel(), source, candidate, RepairDiff(source, candidate, round: 2),
                ApprovedTarget().ToTarget(), 1, "apr-repair-0001", Reviewer, Issued, Expires)).Code);
    }

    // --------------------------------------------------------------------------------------------
    // Happy path
    // --------------------------------------------------------------------------------------------

    [Fact]
    public async Task BoundApprovalSignedByAnExternalIdP_AuthorizesOnce()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        EngineeringRepairApprovalDecision decision = await harness.Verifier.VerifyAndConsumeAsync(
            binding, Facts(binding), ApprovedFor(harness, binding), BaseTime);

        Assert.True(decision.IsAuthorized);
        Assert.Equal(EngineeringRepairApprovalCodes.Authorized, decision.ReasonCode);
        Assert.True(decision.Consumed);
        Assert.Equal(binding.BindingSha256, decision.BindingSha256);
        Assert.Equal(binding.RepairRound, decision.RepairRound);
        Assert.Contains("rsa-key-repair", decision.ProviderName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SameApprovalPresentedTwice_IsRejectedAsReplay()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding approval = ApprovedFor(harness, binding);

        Assert.True((await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), approval, BaseTime)).IsAuthorized);
        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), approval, BaseTime),
            EngineeringRepairApprovalCodes.ApprovalReplayed);
    }

    [Fact]
    public void RepairProjection_IsConsumedByTheExistingRuntimeVerifier()
    {
        // The module adapts the shipped verifier; it does not replace its signature checks.
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        ApprovalVerificationResult precheck = harness.External.Verify(
            ApprovedFor(harness, binding),
            binding.Target.Canonical,
            EngineeringRepairApprovalBinding.ApprovalActionKind,
            binding.BindingSha256,
            BaseTime);

        Assert.True(precheck.IsValid);
        Assert.False(precheck.IsPhysicalApprovalValid);
        Assert.False(precheck.IsIntegrityOnly);
    }

    // --------------------------------------------------------------------------------------------
    // Any hash, target, round or expiry change must deny
    // --------------------------------------------------------------------------------------------

    [Fact]
    public async Task SourceProjectDigestChangedAfterApproval_Denies()
    {
        await AssertDrift(facts => facts.With(sourceProjectSha256: Digests[0]),
            EngineeringRepairApprovalCodes.SourceProjectHashMismatch);
    }

    [Fact]
    public async Task SourceProgramDigestChangedAfterApproval_Denies()
    {
        await AssertDrift(facts => facts.With(sourceProgramSha256: Digests[1]),
            EngineeringRepairApprovalCodes.SourceProgramHashMismatch);
    }

    [Fact]
    public async Task DiffDigestChangedAfterApproval_Denies()
    {
        await AssertDrift(facts => facts.With(diffSha256: Digests[3]),
            EngineeringRepairApprovalCodes.DiffHashMismatch);
    }

    [Fact]
    public async Task ProjectIdentityChanged_Denies()
    {
        await AssertDrift(facts => facts.With(projectId: "proj-other"),
            EngineeringRepairApprovalCodes.ProjectMismatch);
    }

    [Fact]
    public async Task ApprovedForCandidateA_ButCandidateBDelivered_DeniesWithoutBurningTheApproval()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding approval = ApprovedFor(harness, binding);

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(
                binding, Facts(binding).With(candidateProgramSha256: Digests[2]), approval, BaseTime),
            EngineeringRepairApprovalCodes.CandidateHashMismatch);

        // Caught before delegation, so the one-shot token still authorizes the approved repair.
        Assert.True((await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), approval, BaseTime)).IsAuthorized);
    }

    [Theory]
    [InlineData(PlcVendor.Inovance, "KV-800", "KV-880", "KV STUDIO", "10.7.2", "1.3.0")]
    [InlineData(PlcVendor.Keyence, "KV-800", "KV-N14AS", "KV STUDIO", "10.7.2", "1.3.0")]
    [InlineData(PlcVendor.Keyence, "KV-800", "KV-880", "KV STUDIO", "10.7.3", "1.3.0")]
    [InlineData(PlcVendor.Keyence, "KV-800", "KV-880", "KV STUDIO", "10.7.2", null)]
    public async Task ExactTargetChangedAfterApproval_Denies(
        PlcVendor vendor, string productLine, string cpuModel, string ideName, string ideVersion, string? runtimeVersion)
    {
        EngineeringRepairTargetFingerprint moved = EngineeringRepairTargetFingerprint.Create(
            vendor, productLine, cpuModel, ideName, ideVersion, runtimeVersion);

        await AssertDrift(facts => facts.With(target: moved), EngineeringRepairApprovalCodes.TargetMismatch);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ExecutingRoundDiffersFromApprovedRound_Denies(int executingRound)
    {
        await AssertDrift(facts => facts.With(repairRound: executingRound), EngineeringRepairApprovalCodes.RoundMismatch);
    }

    [Fact]
    public async Task RoundCeilingLoweredAfterApproval_Denies()
    {
        await AssertDrift(facts => facts.With(maxRepairRounds: 1), EngineeringRepairApprovalCodes.RoundCeilingMismatch);
    }

    [Fact]
    public async Task ExpiredBinding_DeniesWithoutConsumingTheApproval()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding(issuedAt: BaseTime.AddHours(-2), expiresAt: BaseTime.AddMinutes(-1));

        EngineeringRepairApprovalDecision decision = await harness.Verifier.VerifyAndConsumeAsync(
            binding, Facts(binding), ApprovedFor(harness, binding), BaseTime);

        AssertDenied(decision, EngineeringRepairApprovalCodes.BindingExpired);
        Assert.Contains("expired", decision.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BindingIssuedInTheFuture_Denies()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding(issuedAt: BaseTime.AddMinutes(10), expiresAt: Expires);

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), ApprovedFor(harness, binding), BaseTime),
            EngineeringRepairApprovalCodes.BindingNotYetValid);
    }

    [Fact]
    public async Task BindingAtTheExpiryBoundary_Denies()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), ApprovedFor(harness, binding), binding.ExpiresAt),
            EngineeringRepairApprovalCodes.BindingExpired);
        Assert.False(binding.IsWithinValidityWindow(binding.ExpiresAt));
        Assert.True(binding.IsWithinValidityWindow(binding.ExpiresAt.AddMilliseconds(-1)));
    }

    [Fact]
    public async Task ApprovalWindowChangedAndReSigned_DeniesBecauseTheBindingDigestCommitsToIt()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding widened = Sign(harness.SigningKey, ApprovedFor(harness, binding) with
        {
            ExpiresAt = binding.ExpiresAt.AddDays(30),
        });

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), widened, BaseTime),
            EngineeringRepairApprovalCodes.ApprovalWindowMismatch);
    }

    // --------------------------------------------------------------------------------------------
    // The external approval must commit to this exact binding
    // --------------------------------------------------------------------------------------------

    [Fact]
    public async Task ApprovalSignedForAnotherBindingDigest_Denies()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding evaluated = Binding();
        ApprovalBinding genuineApprovalForSomethingElse = ApprovedFor(harness, Binding(candidate: Digests[4]));

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(evaluated, Facts(evaluated), genuineApprovalForSomethingElse, BaseTime),
            EngineeringRepairApprovalCodes.ApprovalDigestMismatch);
    }

    [Fact]
    public async Task MissingExternalApproval_FailsClosed()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), humanApproval: null, BaseTime),
            EngineeringRepairApprovalCodes.ApprovalMissing);
    }

    [Fact]
    public async Task UnsignedSelfProducedProjection_IsNeverAuthorization()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding unsigned = binding.ToApprovalBindingProjection(Nonce, identityClaims: IdentityClaims());

        Assert.Equal(binding.BindingSha256, unsigned.ProjectHash);
        Assert.Equal(EngineeringRepairApprovalBinding.ApprovalActionKind, unsigned.ActionKind);
        Assert.Equal(binding.Target.Canonical, unsigned.TargetId);
        Assert.Empty(unsigned.Signature);

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), unsigned, BaseTime),
            EngineeringRepairApprovalCodes.ApprovalVerifierRejected);
    }

    [Fact]
    public async Task ApprovalSignedByAForeignKey_IsRejected()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        using RSA attackerKey = RSA.Create(2048);
        ApprovalBinding forged = Sign(attackerKey, binding.ToApprovalBindingProjection(Nonce, identityClaims: IdentityClaims()));

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), forged, BaseTime),
            EngineeringRepairApprovalCodes.ApprovalVerifierRejected);
    }

    [Fact]
    public async Task TamperedSignatureOverAnOtherwiseValidPayload_IsRejected()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding tampered = ApprovedFor(harness, binding) with { Signature = Digests[0] };

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), tampered, BaseTime),
            EngineeringRepairApprovalCodes.ApprovalVerifierRejected);
    }

    [Fact]
    public async Task ApprovalIdentityDrift_DeniesEvenWhenReSigned()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        await AssertApprovalDrift(harness, binding, drifted => drifted with { ActionKind = "DownloadProgram" },
            EngineeringRepairApprovalCodes.ApprovalActionMismatch);
        await AssertApprovalDrift(harness, binding, drifted => drifted with { ApprovalId = "apr-repair-9999" },
            EngineeringRepairApprovalCodes.ApprovalIdMismatch);
        await AssertApprovalDrift(harness, binding, drifted => drifted with { ApprovedBy = "mallory@example.com" },
            EngineeringRepairApprovalCodes.ApprovalReviewerMismatch);
        await AssertApprovalDrift(harness, binding, drifted => drifted with { TargetId = "some-other-target" },
            EngineeringRepairApprovalCodes.ApprovalTargetMismatch);
        await AssertApprovalDrift(harness, binding, drifted => drifted with { IssuedAt = drifted.IssuedAt.AddMinutes(-1) },
            EngineeringRepairApprovalCodes.ApprovalWindowMismatch);
    }

    [Fact]
    public async Task ApprovalProjectHashNotNormalized_Denies()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        await AssertApprovalDrift(harness, binding,
            drifted => drifted with { ProjectHash = binding.BindingSha256.ToUpperInvariant() },
            EngineeringRepairApprovalCodes.ApprovalDigestMismatch);
    }

    [Theory]
    [InlineData("target_serial", EngineeringRepairApprovalCodes.ApprovalTargetMismatch)]
    [InlineData("nonce", EngineeringRepairApprovalCodes.ApprovalMetadataMissing)]
    [InlineData("idp_token", EngineeringRepairApprovalCodes.ApprovalVerifierRejected)]
    public async Task MissingSignedAttestationSlots_FailClosed(string key, string expectedCode)
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding projection = ApprovedFor(harness, binding);
        Dictionary<string, string> metadata = new(projection.Metadata!, StringComparer.Ordinal) { [key] = " " };

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(
                binding, Facts(binding), Sign(harness.SigningKey, projection with { Metadata = metadata }), BaseTime),
            expectedCode);
    }

    [Theory]
    [InlineData("repair_binding_sha256", EngineeringRepairApprovalCodes.ApprovalDigestMismatch)]
    [InlineData("repair_round", EngineeringRepairApprovalCodes.RoundMismatch)]
    [InlineData("repair_max_rounds", EngineeringRepairApprovalCodes.RoundCeilingMismatch)]
    public async Task AuditClaimContradictingTheBinding_Denies(string key, string expectedCode)
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding projection = ApprovedFor(harness, binding);
        string lying = key switch
        {
            "repair_round" => "3",
            "repair_max_rounds" => "1",
            _ => Digests[4],
        };
        Dictionary<string, string> metadata = new(projection.Metadata!, StringComparer.Ordinal) { [key] = lying };

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(
                binding, Facts(binding), Sign(harness.SigningKey, projection with { Metadata = metadata }), BaseTime),
            expectedCode);
    }

    [Fact]
    public async Task NullMetadata_FailsClosed()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding stripped = Sign(harness.SigningKey, ApprovedFor(harness, binding) with { Metadata = null });

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), stripped, BaseTime),
            EngineeringRepairApprovalCodes.ApprovalMetadataMissing);
    }

    // --------------------------------------------------------------------------------------------
    // Client bool and self-made approval are never human authorization
    // --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("approval_channel", "client_bool")]
    [InlineData("approval_channel", "self-minted")]
    [InlineData("approval_channel", "true")]
    [InlineData("approval_channel", "agent")]
    [InlineData("source", "mcp-client")]
    [InlineData("origin", "auto")]
    public async Task ApprovalClaimingClientSideOrSelfAuthorization_Denies(string key, string value)
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding projection = ApprovedFor(harness, binding);
        Dictionary<string, string> metadata = new(projection.Metadata!, StringComparer.Ordinal) { [key] = value };

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(
                binding, Facts(binding), Sign(harness.SigningKey, projection with { Metadata = metadata }), BaseTime),
            EngineeringRepairApprovalCodes.ApprovalClientAuthorized);
    }

    [Fact]
    public async Task ApprovalDeclaresNonHumanOrigin_Denies()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        Dictionary<string, string> claims = IdentityClaims();
        claims["is_human"] = "false";

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(
                binding, Facts(binding),
                Sign(harness.SigningKey, binding.ToApprovalBindingProjection(Nonce, identityClaims: claims)), BaseTime),
            EngineeringRepairApprovalCodes.ApprovalClientAuthorized);
    }

    [Fact]
    public async Task ApprovalClaimingVendorNativeEvidence_Denies()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding projection = ApprovedFor(harness, binding);
        Dictionary<string, string> metadata = new(projection.Metadata!, StringComparer.Ordinal)
        {
            ["is_vendor_native_evidence"] = "true",
        };

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(
                binding, Facts(binding), Sign(harness.SigningKey, projection with { Metadata = metadata }), BaseTime),
            EngineeringRepairApprovalCodes.ApprovalClientAuthorized);
    }

    [Fact]
    public async Task OversizedAdvisoryClaim_DoesNotCrashAndGrantsNothingOnItsOwn()
    {
        // The stack-versus-heap buffer choice must not become a detection bypass and must not exhaust
        // the stack. An oversized ordinary value is inert: authorization still comes only from the
        // externally signed, human-attested, once-consumed approval.
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding projection = ApprovedFor(harness, binding);
        Dictionary<string, string> metadata = new(projection.Metadata!, StringComparer.Ordinal)
        {
            ["approval_channel"] = new string('a', 200_000),
        };

        EngineeringRepairApprovalDecision decision = await harness.Verifier.VerifyAndConsumeAsync(
            binding, Facts(binding), Sign(harness.SigningKey, projection with { Metadata = metadata }), BaseTime);

        Assert.NotEqual(EngineeringRepairApprovalCodes.ApprovalClientAuthorized, decision.ReasonCode);
        Assert.True(decision.IsAuthorized);
        Assert.False(decision.IsNativeVerifiedEvidence);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(4_096)]
    public async Task SeparatorPaddingBeyondTheStackBuffer_IsStillDetectedAndDenies(int paddingChars)
    {
        // A self-minted marker buried under thousands of separators must not evade detection just
        // because the value grew past the stack buffer.
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding projection = ApprovedFor(harness, binding);
        Dictionary<string, string> metadata = new(projection.Metadata!, StringComparer.Ordinal)
        {
            ["approval_channel"] = new string('-', paddingChars) + "self-minted" + new string(' ', paddingChars),
        };

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(
                binding, Facts(binding), Sign(harness.SigningKey, projection with { Metadata = metadata }), BaseTime),
            EngineeringRepairApprovalCodes.ApprovalClientAuthorized);
    }

    [Theory]
    [InlineData("SELF-MINTED")]
    [InlineData("self_minted")]
    [InlineData("  auto  ")]
    [InlineData("MCP-CLIENT")]
    [InlineData("Client-Bool")]
    public async Task PaddedOrCasedSelfAuthorizationClaim_StillDenies(string value)
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding projection = ApprovedFor(harness, binding);
        Dictionary<string, string> metadata = new(projection.Metadata!, StringComparer.Ordinal)
        {
            ["approval_channel"] = value,
        };

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(
                binding, Facts(binding), Sign(harness.SigningKey, projection with { Metadata = metadata }), BaseTime),
            EngineeringRepairApprovalCodes.ApprovalClientAuthorized);
    }

    [Fact]
    public void ApprovalBindingProjection_AcceptsOnlyFixedAttestationKeys()
    {
        EngineeringRepairApprovalBinding binding = Binding();

        // The projection metadata is a closed set: only the keys the shipped attestation validator reads.
        foreach (string permitted in EngineeringRepairApprovalBinding.PermittedIdentityClaimKeys)
        {
            ApprovalBinding projection = binding.ToApprovalBindingProjection(
                Nonce, identityClaims: new Dictionary<string, string>(StringComparer.Ordinal) { [permitted] = "v" });
            Assert.Equal("v", projection.Metadata![permitted]);
        }

        string[] rejected =
        [
            "is_vendor_native_evidence",
            "repair_binding_sha256",
            "offline_only",
            "approval_channel",
            "target_serial",
            "nonce",
            "custom_claim",
        ];

        foreach (string key in rejected)
        {
            EngineeringRepairApprovalBindingException error = Assert.Throws<EngineeringRepairApprovalBindingException>(
                () => binding.ToApprovalBindingProjection(Nonce, identityClaims:
                    new Dictionary<string, string>(StringComparer.Ordinal) { [key] = "spoof" }));
            Assert.Equal(EngineeringRepairApprovalCodes.ApprovalMetadataKeyRejected, error.Code);
        }
    }

    [Fact]
    public void ApprovalBindingProjection_FixedClaimsAreAuthoritativeAndNonNative()
    {
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding projection = binding.ToApprovalBindingProjection(Nonce, identityClaims: IdentityClaims());

        Assert.Equal("false", projection.Metadata!["is_vendor_native_evidence"]);
        Assert.Equal(binding.BindingSha256, projection.Metadata!["repair_binding_sha256"]);
        Assert.Equal("true", projection.Metadata!["offline_only"]);
        Assert.Equal(binding.Target.TargetSha256, projection.Metadata!["target_serial"]);
        Assert.Equal(EngineeringRepairApprovalBinding.ApprovalActionKind, projection.ActionKind);
        Assert.Equal(binding.BindingSha256, projection.ProjectHash);

        // No identity claim can be dropped: the shipped attestation validator needs all four.
        Assert.Equal(IdpToken, projection.Metadata!["idp_token"]);
        Assert.Equal("true", projection.Metadata!["is_human"]);
        Assert.Equal(IdpIssuer, projection.Metadata!["issuer"]);
        Assert.Equal(IdpClaims, projection.Metadata!["claims"]);
    }

    [Fact]
    public void AuthorizationSurfaceAcceptsNoBooleanAnywhere()
    {
        MethodInfo[] methods = typeof(EngineeringRepairApprovalBindingVerifier)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        Assert.NotEmpty(methods);
        Assert.All(methods, method => Assert.DoesNotContain(method.GetParameters(), parameter => parameter.ParameterType == typeof(bool)));
        Assert.Empty(typeof(EngineeringRepairApprovalBindingVerifier).GetProperties(BindingFlags.Public | BindingFlags.Instance));
    }

    [Fact]
    public void MissingExternalVerifier_CannotBeConstructed()
    {
        Assert.Throws<ArgumentNullException>(() => new EngineeringRepairApprovalBindingVerifier(null!));
    }

    [Fact]
    public async Task HmacIntegrityOnlyApproval_NeverAuthorizesARepair()
    {
        byte[] key = Encoding.UTF8.GetBytes("fake-shared-key-for-integrity-tests");
        ApprovalBindingVerifier symmetric = new(
            externalValidator: new HmacExternalSignatureValidator("legacy-hmac", key),
            replayConsumer: new InMemoryApprovalReplayConsumer(),
            allowHmacForIntegrityOnly: true);
        EngineeringRepairApprovalBinding binding = Binding();
        ApprovalBinding signed = binding.ToApprovalBindingProjection(Nonce, identityClaims: IdentityClaims());
        signed = signed with { Signature = HmacExternalSignatureValidator.Sign(signed, key) };

        AssertDenied(
            await new EngineeringRepairApprovalBindingVerifier(symmetric)
                .VerifyAndConsumeAsync(binding, Facts(binding), signed, BaseTime),
            EngineeringRepairApprovalCodes.ApprovalIntegrityOnly);
    }

    [Fact]
    public async Task NonConsumingPrecheckResult_NeverAuthorizes()
    {
        EngineeringRepairApprovalBinding binding = Binding();

        AssertDenied(
            await new EngineeringRepairApprovalBindingVerifier(new DryRunVerifier()).VerifyAndConsumeAsync(
                binding, Facts(binding), ApprovedFor(CreateHarness(), binding), BaseTime),
            EngineeringRepairApprovalCodes.ApprovalNotPhysical);
    }

    [Fact]
    public async Task MissingAttestationProvider_FailsClosedThroughDelegation()
    {
        Harness harness = CreateHarness(attestation: false);
        EngineeringRepairApprovalBinding binding = Binding();

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), ApprovedFor(harness, binding), BaseTime),
            EngineeringRepairApprovalCodes.ApprovalVerifierRejected);
    }

    [Fact]
    public async Task ThrowingExternalVerifier_FailsClosed()
    {
        EngineeringRepairApprovalBinding binding = Binding();

        EngineeringRepairApprovalDecision decision = await new EngineeringRepairApprovalBindingVerifier(new ThrowingVerifier())
            .VerifyAndConsumeAsync(binding, Facts(binding), ApprovedFor(CreateHarness(), binding), BaseTime);

        AssertDenied(decision, EngineeringRepairApprovalCodes.ApprovalVerifierUnavailable);
        Assert.Contains("fail-closed", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationPropagatesInsteadOfProducingADecision()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        using CancellationTokenSource source = new();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Verifier.VerifyAndConsumeAsync(
            binding, Facts(binding), ApprovedFor(harness, binding), BaseTime, source.Token));
    }

    [Fact]
    public async Task NullFacts_FailClosed()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, observed: null!, ApprovedFor(harness, binding), BaseTime),
            EngineeringRepairApprovalCodes.FactsMissing);
    }

    // --------------------------------------------------------------------------------------------
    // Evidence boundary: a repair approval is never native verification evidence
    // --------------------------------------------------------------------------------------------

    [Fact]
    public async Task GrantedDecision_StillClaimsNoNativeEvidenceAndNoPhysicalAction()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        EngineeringRepairApprovalDecision decision = await harness.Verifier.VerifyAndConsumeAsync(
            binding, Facts(binding), ApprovedFor(harness, binding), BaseTime);

        Assert.True(decision.IsAuthorized);
        Assert.False(decision.IsNativeVerifiedEvidence);
        Assert.False(decision.VendorCompileEvidence);
        Assert.False(decision.PhysicalActionPermitted);
        Assert.False(decision.AuthorizesDownloadOrRunStop);
        Assert.Equal("false", decision.EvidenceFlags["nativeVerifiedEvidence"]);
        Assert.Equal("false", decision.EvidenceFlags["vendorCompileExecuted"]);
        Assert.Equal("false", decision.EvidenceFlags["physicalActionPermitted"]);
        Assert.Equal("true", decision.EvidenceFlags["offlineOnly"]);
        Assert.Contains("not vendor-native evidence", decision.EvidenceFlags["evidenceBoundary"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvidenceCeilingMembersAreReadOnlyAndSurviveDecisionCloning()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();
        EngineeringRepairApprovalDecision granted = await harness.Verifier.VerifyAndConsumeAsync(
            binding, Facts(binding), ApprovedFor(harness, binding), BaseTime);

        PropertyInfo[] evidence = typeof(EngineeringRepairApprovalDecision).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.Name is nameof(EngineeringRepairApprovalDecision.IsNativeVerifiedEvidence)
                or nameof(EngineeringRepairApprovalDecision.VendorCompileEvidence)
                or nameof(EngineeringRepairApprovalDecision.PhysicalActionPermitted)
                or nameof(EngineeringRepairApprovalDecision.AuthorizesDownloadOrRunStop)
                or nameof(EngineeringRepairApprovalDecision.EvidenceFlags))
            .ToArray();

        Assert.Equal(5, evidence.Length);
        Assert.All(evidence, property => Assert.Null(property.GetSetMethod(nonPublic: true)));
        Assert.False(granted.IsNativeVerifiedEvidence);
        Assert.Equal(granted.EvidenceFlags, granted.EvidenceFlags);
    }

    [Fact]
    public async Task DenialsKeepTheSameEvidenceBoundaryAsGrants()
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        EngineeringRepairApprovalDecision denied = await harness.Verifier.VerifyAndConsumeAsync(
            binding, Facts(binding), humanApproval: null, BaseTime);

        Assert.Equal(EngineeringRepairApprovalDecision.EvidenceBoundary, denied.EvidenceFlags["evidenceBoundary"]);
        Assert.False(denied.IsNativeVerifiedEvidence);
        Assert.NotNull(binding);
    }

    [Fact]
    public async Task LiveObjectOverload_AuthorizesTheSameRepairAndDeniesADifferentCandidate()
    {
        // Root's BuildRepair adapter observes from live objects without transcribing any hash.
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        EngineeringTarget target = ApprovedTarget().ToTarget();
        BuildRepairDiff diff = RepairDiff(source, candidate);
        EngineeringProject project = ProjectModel();

        EngineeringRepairApprovalBinding binding = EngineeringRepairApprovalBinding.CreateForRepair(
            project, source, candidate, diff, target, 3, "apr-repair-0001", Reviewer, Issued, Expires);

        Harness harness = CreateHarness();
        ApprovalBinding approval = ApprovedFor(harness, binding);

        EngineeringRepairApprovalDecision granted = await harness.Verifier.VerifyAndConsumeAsync(
            binding, project, source, candidate, diff, target, 3, approval, asOfUtc: BaseTime);
        Assert.True(granted.IsAuthorized);
        Assert.Equal(binding.BindingSha256, granted.BindingSha256);

        // A different candidate delivered at execution time is refused, and the token stays usable.
        EngineeringRepairApprovalDecision denied = await harness.Verifier.VerifyAndConsumeAsync(
            binding, project, source, ProgramOther(), diff, target, 3, approval, asOfUtc: BaseTime);
        AssertDenied(denied, EngineeringRepairApprovalCodes.CandidateHashMismatch);
    }

    [Fact]
    public async Task LiveObjectOverload_FailsClosedOnMalformedObservation()
    {
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        EngineeringTarget target = ApprovedTarget().ToTarget();
        BuildRepairDiff diff = RepairDiff(source, candidate);

        EngineeringRepairApprovalBinding binding = EngineeringRepairApprovalBinding.CreateForRepair(
            ProjectModel(), source, candidate, diff, target, 3, "apr-repair-0001", Reviewer, Issued, Expires);
        Harness harness = CreateHarness();

        // An unbounded target component must deny rather than throw out of the approval path.
        EngineeringTarget bad = new(PlcVendor.Keyence, "KV-800", new string('c', 200), "KV STUDIO", "10.7.2");
        EngineeringRepairApprovalDecision decision = await harness.Verifier.VerifyAndConsumeAsync(
            binding, ProjectModel(), source, candidate, diff, bad, 3, ApprovedFor(harness, binding), asOfUtc: BaseTime);

        Assert.False(decision.IsAuthorized);
        Assert.Equal(EngineeringRepairApprovalCodes.InvalidTarget, decision.ReasonCode);
    }

    private static LadderProgram ProgramOther() => new()
    {
        SchemaVersion = "1.0",
        ProgramId = "prog-1",
        Networks =
        [
            new LadderNetwork
            {
                Id = "net-1",
                Nodes = [new LadderNode { Id = "n1", Kind = LadderElementKind.NormallyClosedContact, Variable = "Other" }],
            },
        ],
    };

    [Fact]
    public void PersistedProjectDigest_DiffersFromInMemorySerializeAndMustFeedTheBinding()
    {
        // The store writes the project through SerializeCanonicalProject (ordinal-sorted keys, compact
        // JSON), so the persisted artifact hash is NOT SHA-256 of EngineeringJson.Serialize(project).
        // Approvals taken with the store wired must commit to the persisted value.
        EngineeringProject project = ProjectModel();
        byte[] canonicalBytes = Encoding.UTF8.GetBytes(
            "{\"alarms\":[],\"cpuModel\":\"KV-880\",\"languagePreference\":[],\"name\":\"Conveyor\"," +
            "\"productLine\":\"KV-800\",\"projectId\":\"proj-conveyor-01\",\"schemaVersion\":\"1.0\"," +
            "\"vendor\":\"Keyence\"}");

        string persisted = EngineeringRepairHashing.ComputePersistedProjectSha256(canonicalBytes);
        string inMemory = EngineeringRepairHashing.ComputeProjectSha256(project);

        Assert.True(EngineeringRepairHashing.IsNormalizedSha256(persisted));
        Assert.NotEqual(persisted, inMemory);

        // Both halves of the binding accept the persisted value and then match.
        EngineeringRepairApprovalBinding binding = EngineeringRepairApprovalBinding.CreateForRepair(
            project, Ladder(timed: false), Ladder(timed: true), RepairDiff(Ladder(timed: false), Ladder(timed: true)),
            ApprovedTarget().ToTarget(), 3, "apr-repair-0001", Reviewer, Issued, Expires, persistedProjectSha256: persisted);
        Assert.Equal(persisted, binding.SourceProjectSha256);

        EngineeringRepairApprovalFacts facts = EngineeringRepairApprovalFacts.Observe(
            project, Ladder(timed: false), Ladder(timed: true), RepairDiff(Ladder(timed: false), Ladder(timed: true)),
            ApprovedTarget().ToTarget(), 3, persisted);
        Assert.Equal(binding.SourceProjectSha256, facts.SourceProjectSha256);
    }

    [Fact]
    public async Task BindingBuiltOnInMemoryProjectDigest_DeniesWhenWorkflowReportsPersistedDigest()
    {
        // Exactly the mis-wiring root warned about: workflow signs against snapshot.Artifact.Sha256.
        EngineeringProject project = ProjectModel();
        LadderProgram source = Ladder(timed: false);
        LadderProgram candidate = Ladder(timed: true);
        BuildRepairDiff diff = RepairDiff(source, candidate);
        EngineeringTarget target = ApprovedTarget().ToTarget();

        EngineeringRepairApprovalBinding approvedInMemory = EngineeringRepairApprovalBinding.CreateForRepair(
            project, source, candidate, diff, target, 3, "apr-repair-0001", Reviewer, Issued, Expires);
        const string persistedValue = "9e37594a7c5f0b8d6e1f02a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7";

        Harness harness = CreateHarness();
        EngineeringRepairApprovalDecision decision = await harness.Verifier.VerifyAndConsumeAsync(
            approvedInMemory, project, source, candidate, diff, target, 3, ApprovedFor(harness, approvedInMemory),
            persistedProjectSha256: persistedValue, asOfUtc: BaseTime);

        Assert.False(decision.IsAuthorized);
        Assert.Equal(EngineeringRepairApprovalCodes.SourceProjectHashMismatch, decision.ReasonCode);
    }

    [Fact]
    public void ComputePersistedProjectDigest_EnforcesByteBudget()
    {
        Assert.Equal(EngineeringRepairApprovalCodes.HashInputBudgetExceeded, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => EngineeringRepairHashing.ComputePersistedProjectSha256(Array.Empty<byte>())).Code);
        Assert.Equal(EngineeringRepairApprovalCodes.HashInputBudgetExceeded, Assert.Throws<EngineeringRepairApprovalBindingException>(
            () => EngineeringRepairHashing.ComputePersistedProjectSha256(
                new byte[EngineeringRepairCanonical.MaxContentHashInputBytes + 1])).Code);
    }

    // --------------------------------------------------------------------------------------------
    // Helpers
    // --------------------------------------------------------------------------------------------

    private sealed record Harness(
        EngineeringRepairApprovalBindingVerifier Verifier,
        ApprovalBindingVerifier External,
        RSA SigningKey);

    /// <summary>
    /// Wires the shipped runtime verifier: RSA public key only (never the private key), a fake human
    /// attestation provider and an in-memory one-shot replay consumer.
    /// </summary>
    private static Harness CreateHarness(bool attestation = true)
    {
        RSA signingKey = RSA.Create(2048);
        RSA publicKey = RSA.Create();
        publicKey.ImportParameters(signingKey.ExportParameters(includePrivateParameters: false));

        ExternalHumanAttestationValidator? attestationValidator = attestation
            ? new ExternalHumanAttestationValidator("FakeCorpIdP", TrustedIdpCheck())
            : null;

        ApprovalBindingVerifier external = new(
            publicKeyVerifier: new RsaPublicKeySignatureVerifier("rsa-key-repair", publicKey),
            attestationValidator: attestationValidator,
            replayConsumer: new InMemoryApprovalReplayConsumer());

        return new Harness(new EngineeringRepairApprovalBindingVerifier(external), external, signingKey);
    }

    private static Dictionary<string, string> IdentityClaims() => new(StringComparer.Ordinal)
    {
        ["idp_token"] = IdpToken,
        ["is_human"] = "true",
        ["issuer"] = IdpIssuer,
        ["claims"] = IdpClaims,
    };

    private static ApprovalBinding Sign(RSA rsa, ApprovalBinding unsigned)
    {
        byte[] payload = Encoding.UTF8.GetBytes(ApprovalBindingVerifier.ComputeCanonicalBindingPayload(unsigned));
        return unsigned with { Signature = Convert.ToHexString(rsa.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) };
    }

    private static ApprovalBinding ApprovedFor(Harness harness, EngineeringRepairApprovalBinding binding)
        => Sign(harness.SigningKey, binding.ToApprovalBindingProjection(Nonce, identityClaims: IdentityClaims()));

    private static Task AssertApprovalDrift(
        Harness harness, EngineeringRepairApprovalBinding binding, Func<ApprovalBinding, ApprovalBinding> drift, string expectedCode)
    {
        ApprovalBinding drifted = Sign(harness.SigningKey, drift(ApprovedFor(harness, binding)));
        return AssertDriftAsync(harness, binding, drifted, expectedCode);
    }

    private static async Task AssertDriftAsync(
        Harness harness, EngineeringRepairApprovalBinding binding, ApprovalBinding approval, string expectedCode)
        => AssertDenied(await harness.Verifier.VerifyAndConsumeAsync(binding, Facts(binding), approval, BaseTime), expectedCode);

    private static async Task AssertDrift(
        Func<EngineeringRepairApprovalFacts, EngineeringRepairApprovalFacts> drift, string expectedCode)
    {
        Harness harness = CreateHarness();
        EngineeringRepairApprovalBinding binding = Binding();

        AssertDenied(
            await harness.Verifier.VerifyAndConsumeAsync(binding, drift(Facts(binding)), ApprovedFor(harness, binding), BaseTime),
            expectedCode);
    }

    private static EngineeringRepairTargetFingerprint ApprovedTarget(PlcVendor vendor = PlcVendor.Keyence) =>
        EngineeringRepairTargetFingerprint.Create(vendor, "KV-800", "KV-880", "KV STUDIO", "10.7.2", "1.3.0");

    private static EngineeringRepairApprovalBinding Binding(
        string? projectId = null,
        EngineeringRepairTargetFingerprint? target = null,
        string? sourceProject = null,
        string? sourceProgram = null,
        string? candidate = null,
        string? diff = null,
        int round = 1,
        int maxRounds = 3,
        string approvalId = "apr-repair-0001",
        string reviewer = Reviewer,
        DateTimeOffset? issuedAt = null,
        DateTimeOffset? expiresAt = null)
        => EngineeringRepairApprovalBinding.Create(
            projectId ?? ProjectName,
            target ?? ApprovedTarget(),
            sourceProject ?? SourceProjectDigest,
            sourceProgram ?? SourceProgramDigest,
            candidate ?? CandidateDigest,
            diff ?? DiffDigest,
            round,
            maxRounds,
            approvalId,
            reviewer,
            issuedAt ?? Issued,
            expiresAt ?? Expires);

    private static EngineeringRepairApprovalFacts Facts(EngineeringRepairApprovalBinding binding)
        => EngineeringRepairApprovalFacts.Create(
            binding.ProjectId,
            binding.Target,
            binding.SourceProjectSha256,
            binding.SourceProgramSha256,
            binding.CandidateProgramSha256,
            binding.DiffSha256,
            binding.RepairRound,
            binding.MaxRepairRounds);

    private static Func<ApprovalBinding, (bool IsValid, string? Reason)> TrustedIdpCheck() => approval =>
    {
        if (approval.Metadata is null)
            return (false, "Fake IdP: metadata is null.");
        if (!approval.Metadata.TryGetValue("idp_token", out string? token) || token != IdpToken)
            return (false, "Fake IdP: token mismatch.");
        if (!string.Equals(approval.ApprovedBy, Reviewer, StringComparison.OrdinalIgnoreCase))
            return (false, "Fake IdP: approver does not match the token subject.");
        if (!approval.Metadata.TryGetValue("issuer", out string? issuer) || issuer != IdpIssuer)
            return (false, "Fake IdP: untrusted issuer.");
        if (!approval.Metadata.TryGetValue("claims", out string? claims) || !claims.Contains(IdpClaims, StringComparison.Ordinal))
            return (false, "Fake IdP: required claim missing.");
        return (true, null);
    };

    private static void AssertDenied(EngineeringRepairApprovalDecision decision, string expectedCode)
    {
        Assert.False(decision.IsAuthorized);
        Assert.Equal(expectedCode, decision.ReasonCode);
        Assert.False(decision.Consumed);
        Assert.False(decision.IsNativeVerifiedEvidence);
        Assert.False(decision.PhysicalActionPermitted);
        Assert.False(decision.VendorCompileEvidence);
    }

    /// <summary>Test doubles standing in for weaker external verifiers. Production must not use these.</summary>
    private sealed class DryRunVerifier : IApprovalBindingVerifier
    {
        public ApprovalVerificationResult Verify(
            ApprovalBinding? binding, string expectedTargetId, string expectedActionKind, string expectedProjectHash, DateTimeOffset? asOfUtc = null)
            => new(true, null, ExternalIdentityProviderConfigured: true, ProviderName: "dry-run", IsPhysicalApprovalValid: false);

        public ValueTask<ApprovalVerificationResult> VerifyAndConsumeAsync(
            ApprovalBinding? binding, string expectedTargetId, string expectedActionKind, string expectedProjectHash,
            DateTimeOffset? asOfUtc = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Verify(binding, expectedTargetId, expectedActionKind, expectedProjectHash, asOfUtc));
    }

    private sealed class ThrowingVerifier : IApprovalBindingVerifier
    {
        public ApprovalVerificationResult Verify(
            ApprovalBinding? binding, string expectedTargetId, string expectedActionKind, string expectedProjectHash, DateTimeOffset? asOfUtc = null)
            => new(false, "unused", false);

        public ValueTask<ApprovalVerificationResult> VerifyAndConsumeAsync(
            ApprovalBinding? binding, string expectedTargetId, string expectedActionKind, string expectedProjectHash,
            DateTimeOffset? asOfUtc = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("external verifier exploded");
    }
}
