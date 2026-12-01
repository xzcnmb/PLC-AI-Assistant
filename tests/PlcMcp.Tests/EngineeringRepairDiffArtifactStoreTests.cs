using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Vendors.Abstractions;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed class EngineeringRepairDiffArtifactStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp-repair-diff-" + Guid.NewGuid().ToString("N"));
    private readonly EngineeringProjectArtifactStore _store;
    private readonly EngineeringProject _project = Project();
    private static readonly EngineeringTarget Target = new(PlcVendor.Generic, "offline", "cpu-1", "Mock IDE", "1.0", "runtime-1");

    public EngineeringRepairDiffArtifactStoreTests()
    {
        _store = new(_root);
        _store.SaveProject(_project);
    }

    [Fact]
    public void Evidence_binds_actual_source_bytes_program_hashes_exact_target_and_the_entire_record_without_authorizing_it()
    {
        BuildRepairDiff diff = Diff() with { Applied = true };
        StoredEngineeringProjectSnapshot source = _store.ReadProjectSnapshot(_project.ProjectId);
        StoredEngineeringArtifact artifact = _store.SaveRepairDiffEvidence(_project, Target, diff);
        byte[] content = File.ReadAllBytes(Path.Combine(_root, artifact.RelativePath));

        Assert.True(artifact.Persisted);
        Assert.Equal("repair-diff-json", artifact.Kind);
        Assert.Equal("repair-diff-" + Hash(content), artifact.ArtifactId);
        Assert.Equal(Hash(content), artifact.Sha256);
        Assert.Equal(content.LongLength, artifact.Size);
        Assert.True(content.Length <= EngineeringProjectArtifactStore.MaxDiffArtifactBytes);
        using JsonDocument document = JsonDocument.Parse(content);
        JsonElement root = document.RootElement;
        Assert.Equal("1.0", root.GetProperty("schemaVersion").GetString());
        Assert.Equal(_project.ProjectId, root.GetProperty("projectId").GetString());
        Assert.Equal(source.Artifact.Sha256, root.GetProperty("sourceProjectSha256").GetString());
        Assert.Equal(Hash(source.Content), root.GetProperty("sourceProjectSha256").GetString());
        Assert.Equal(EngineeringRepairHashing.ComputeProgramSha256(EngineeringJson.Deserialize<LadderProgram>(diff.BeforeJson)!), root.GetProperty("beforeProgramSha256").GetString());
        Assert.Equal(EngineeringRepairHashing.ComputeProgramSha256(EngineeringJson.Deserialize<LadderProgram>(diff.AfterJson)!), root.GetProperty("afterProgramSha256").GetString());
        Assert.Equal(EngineeringRepairHashing.ComputeDiffSha256(diff), root.GetProperty("diffSha256").GetString());
        Assert.Equal(EngineeringRepairHashing.ComputeDiffRecordSha256(diff), root.GetProperty("diffRecordSha256").GetString());
        EngineeringRepairTargetFingerprint fingerprint = EngineeringRepairTargetFingerprint.From(Target);
        Assert.Equal(fingerprint.Canonical, root.GetProperty("targetCanonical").GetString());
        Assert.Equal(fingerprint.TargetSha256, root.GetProperty("targetSha256").GetString());
        Assert.Equal(Target.RuntimeVersion, root.GetProperty("target").GetProperty("runtimeVersion").GetString());
        Assert.Equal(diff, EngineeringJson.Deserialize<BuildRepairDiff>(root.GetProperty("diff").GetRawText()));
        Assert.True(root.GetProperty("diff").GetProperty("applied").GetBoolean());
        Assert.False(root.GetProperty("isVendorNativeArtifact").GetBoolean());
        Assert.False(root.GetProperty("isVendorNativePackage").GetBoolean());
        Assert.Equal("not_run", root.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.Equal("not_verified", root.GetProperty("approvalStatus").GetString());
        Assert.Equal("pending", root.GetProperty("reviewStatus").GetString());
        Assert.Equal("none", root.GetProperty("authorizationEffect").GetString());
        Assert.Contains("Applied=true does not verify approval", root.GetProperty("stateDisclosure").GetString(), StringComparison.Ordinal);
        Assert.Contains("Applied and ValidationPassed are excluded", root.GetProperty("hashScopes").GetProperty("diffSha256").GetString(), StringComparison.Ordinal);
        Assert.Contains("record identity only", root.GetProperty("hashScopes").GetProperty("diffRecordSha256").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Same_record_is_idempotent_across_parallel_writers_and_a_restart()
    {
        BuildRepairDiff diff = Diff();
        StoredEngineeringArtifact[] artifacts = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => _store.SaveRepairDiffEvidence(_project, Target, diff))));
        Assert.All(artifacts, artifact => Assert.Equal(artifacts[0], artifact));
        Assert.Equal(artifacts[0], new EngineeringProjectArtifactStore(_root).SaveRepairDiffEvidence(_project, Target, diff));
        Assert.Single(Directory.EnumerateFiles(_root, "repair-diff-*.json", SearchOption.AllDirectories));
        Assert.Equal(2, _store.GetArtifacts(_project.ProjectId).Count);
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp_*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_lifecycle_state_change_is_a_new_evidence_record_not_an_approval_for_the_previous_record()
    {
        BuildRepairDiff reviewed = Diff();
        BuildRepairDiff applied = reviewed with { Applied = true };
        StoredEngineeringArtifact proposalArtifact = _store.SaveRepairDiffEvidence(_project, Target, reviewed);
        StoredEngineeringArtifact finalArtifact = _store.SaveRepairDiffEvidence(_project, Target, applied);
        Assert.NotEqual(proposalArtifact.ArtifactId, finalArtifact.ArtifactId);
        Assert.Equal(EngineeringRepairHashing.ComputeDiffSha256(reviewed), EngineeringRepairHashing.ComputeDiffSha256(applied));
        Assert.NotEqual(EngineeringRepairHashing.ComputeDiffRecordSha256(reviewed), EngineeringRepairHashing.ComputeDiffRecordSha256(applied));
        using JsonDocument finalDocument = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_root, finalArtifact.RelativePath)));
        Assert.Equal("not_verified", finalDocument.RootElement.GetProperty("approvalStatus").GetString());
        Assert.Equal(3, _store.GetArtifacts(_project.ProjectId).Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Repair_rounds_outside_the_agent_ceiling_fail_without_writing(int round)
    {
        AssertCode("E_REPAIR_DIFF_ROUND", () => _store.SaveRepairDiffEvidence(_project, Target, Diff() with { RepairRound = round }));
        AssertOnlySourceRemains();
    }

    [Theory]
    [InlineData("before-json")]
    [InlineData("after-json")]
    [InlineData("schema-version")]
    [InlineData("unknown-field")]
    [InlineData("null-nodes")]
    [InlineData("undeclared-variable")]
    public void Both_snapshots_require_real_valid_ladder_schema_structure_and_declared_variables(string invalid)
    {
        BuildRepairDiff diff = Diff();
        diff = invalid switch
        {
            "before-json" => diff with { BeforeJson = "{" },
            "after-json" => diff with { AfterJson = "null" },
            "schema-version" => diff with { AfterJson = diff.AfterJson.Replace("\"schemaVersion\": \"1.0\"", "\"schemaVersion\": \"99.0\"", StringComparison.Ordinal) },
            "unknown-field" => diff with { AfterJson = "{\"schemaVersion\":\"1.0\",\"programId\":\"MAIN\",\"networks\":[],\"unexpected\":true}" },
            "null-nodes" => diff with { AfterJson = "{\"schemaVersion\":\"1.0\",\"programId\":\"MAIN\",\"networks\":[{\"id\":\"N1\",\"nodes\":null,\"connections\":[]}]}" },
            "undeclared-variable" => diff with { AfterJson = diff.AfterJson.Replace("\"variable\": \"Start\"", "\"variable\": \"Missing\"", StringComparison.Ordinal) },
            _ => throw new InvalidOperationException()
        };
        AssertCode("E_REPAIR_DIFF_PROGRAM", () => _store.SaveRepairDiffEvidence(_project, Target, diff));
        AssertOnlySourceRemains();
    }

    [Theory]
    [InlineData("raw-text")]
    [InlineData("escaped-json")]
    [InlineData("invalid-unicode")]
    public void Byte_and_unicode_budgets_reject_evidence_before_publication(string invalid)
    {
        BuildRepairDiff diff = Diff();
        diff = invalid switch
        {
            "raw-text" => diff with { DiffText = new string('x', EngineeringProjectArtifactStore.MaxDiffArtifactBytes) },
            "escaped-json" => diff with { DiffText = new string('界', 200000) }, // UTF-8 fits; JSON escapes do not.
            "invalid-unicode" => diff with { Summary = "bad\ud800" },
            _ => throw new InvalidOperationException()
        };
        AssertCode(invalid == "invalid-unicode" ? "E_REPAIR_DIFF_SHAPE" : "E_REPAIR_DIFF_BUDGET",
            () => _store.SaveRepairDiffEvidence(_project, Target, diff));
        AssertOnlySourceRemains();
    }

    [Fact]
    public void An_immutable_project_conflict_or_a_conflicting_exact_target_cannot_be_attached()
    {
        AssertCode("E_PROJECT_CONFLICT", () => _store.SaveRepairDiffEvidence(Project(name: "different"), Target, Diff()));
        AssertCode("E_REPAIR_DIFF_TARGET", () => _store.SaveRepairDiffEvidence(_project, Target with { CpuModel = "cpu-other" }, Diff()));
        AssertCode("E_REPAIR_DIFF_TARGET_OR_HASH", () => _store.SaveRepairDiffEvidence(_project, Target with { RuntimeVersion = "" }, Diff()));
        AssertCode("E_PROJECT_NOT_FOUND", () => _store.SaveRepairDiffEvidence(Project(id: "missing"), Target, Diff()));
        AssertOnlySourceRemains();
    }

    [Fact]
    public void The_exact_runtime_changes_target_fingerprint_and_evidence_address()
    {
        StoredEngineeringArtifact first = _store.SaveRepairDiffEvidence(_project, Target, Diff());
        StoredEngineeringArtifact changed = _store.SaveRepairDiffEvidence(_project, Target with { RuntimeVersion = "runtime-2" }, Diff());
        Assert.NotEqual(first.ArtifactId, changed.ArtifactId);
        using JsonDocument firstDocument = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_root, first.RelativePath)));
        using JsonDocument secondDocument = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_root, changed.RelativePath)));
        Assert.NotEqual(firstDocument.RootElement.GetProperty("targetSha256").GetString(), secondDocument.RootElement.GetProperty("targetSha256").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Commit_gate_cancellation_and_cross_deadline_rollback_leave_no_final_or_temporary_evidence(bool afterRename)
    {
        using (_store.BeginCommitScope((commit, rollback) =>
        {
            if (afterRename) { commit(); rollback(); }
            throw new OperationCanceledException("Simulated cancelled/deadline-expired workflow.");
        }))
            Assert.Throws<OperationCanceledException>(() => _store.SaveRepairDiffEvidence(_project, Target, Diff()));
        AssertOnlySourceRemains();
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp_*", SearchOption.AllDirectories));
    }

    [Fact]
    public void An_existing_content_address_is_rechecked_and_corrupt_bytes_are_never_replaced()
    {
        StoredEngineeringArtifact artifact = _store.SaveRepairDiffEvidence(_project, Target, Diff());
        string path = Path.Combine(_root, artifact.RelativePath);
        File.WriteAllText(path, "tampered");
        AssertCode("E_ARTIFACT_CORRUPT", () => _store.SaveRepairDiffEvidence(_project, Target, Diff()));
        Assert.Equal("tampered", File.ReadAllText(path));
    }

    [Fact]
    public void Existing_evidence_symlink_is_rejected_even_when_it_resolves_to_the_correct_bytes()
    {
        StoredEngineeringArtifact artifact = _store.SaveRepairDiffEvidence(_project, Target, Diff());
        string path = Path.GetFullPath(Path.Combine(_root, artifact.RelativePath));
        string outside = Path.Combine(_root, "outside-evidence.json");
        File.Move(path, outside);
        File.CreateSymbolicLink(path, outside);
        AssertCode("E_ARTIFACT_PATH", () => _store.SaveRepairDiffEvidence(_project, Target, Diff()));
    }

    [Fact]
    public void Source_symlink_is_rejected_before_any_evidence_directory_is_created()
    {
        StoredEngineeringProjectSnapshot snapshot = _store.ReadProjectSnapshot(_project.ProjectId);
        string path = Path.Combine(_root, snapshot.Artifact.RelativePath);
        string outside = Path.Combine(_root, "outside-project.json");
        File.Move(path, outside);
        File.CreateSymbolicLink(path, outside);
        AssertCode("E_ARTIFACT_PATH", () => _store.SaveRepairDiffEvidence(_project, Target, Diff()));
        Assert.Empty(Directory.EnumerateFiles(_root, "repair-diff-*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public void Project_catalog_budget_still_applies_to_repair_evidence()
    {
        for (int index = 0; index < EngineeringProjectArtifactStore.MaxStoredArtifactsPerProject - 1; index++)
            _store.SaveSimulationResult(_project.ProjectId, "{\"passed\":true,\"sequence\":" + index + "}");
        AssertCode("E_ARTIFACT_BUDGET", () => _store.SaveRepairDiffEvidence(_project, Target, Diff()));
        Assert.Empty(Directory.EnumerateFiles(_root, "repair-diff-*.json", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp_*", SearchOption.AllDirectories));
    }

    private BuildRepairDiff Diff()
    {
        LadderProgram Program(string condition) => DeterministicLogicGenerator.GenerateLadder(_project,
            new DeterministicGenerationRequest("MAIN", [new("R1", "Motor command", condition, "Run", LadderElementKind.OutputCoil, ["REQ-1"])])).Program!;
        return new(1, "Correct an explicitly reviewed Boolean condition.", true,
            EngineeringJson.Serialize(Program("Start")), EngineeringJson.Serialize(Program("NOT Start")),
            "- Run := Start;\n+ Run := NOT Start;\n", false, true, true);
    }

    private static EngineeringProject Project(string id = "repair-diff-source", string name = "Repair diff source") => new()
    {
        ProjectId = id, Name = name, Vendor = PlcVendor.Generic, ProductLine = Target.ProductLine, CpuModel = Target.CpuModel,
        EngineeringSoftware = new(Target.IdeName, Target.IdeVersion),
        Requirements = [new() { Id = "REQ-1", Title = "Motor command", SourceText = "Command motor", ExpectedBehavior = "Command motor" }],
        Variables =
        [
            new() { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new() { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output }
        ]
    };

    private void AssertOnlySourceRemains() { Assert.Single(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)); Assert.Single(_store.GetArtifacts(_project.ProjectId)); }
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private static void AssertCode(string code, Action action) => Assert.Equal(code, Assert.Throws<EngineeringProjectStoreException>(action).Code);
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
