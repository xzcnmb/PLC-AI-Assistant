using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Engineering.Inovance;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Offline, dependency-free tests for <see cref="ReuseBuildEvidenceVerifier"/>.
/// Every case builds synthetic artifacts plus a synthetic upstream report; no IDE, vendor DLL,
/// device or network access is involved.
/// </summary>
public sealed class InovanceReuseEvidenceTests : IDisposable
{
    private const string AutoShop = ReuseBuildEvidenceVerifier.AutoShopBackendId;
    private const string InoProShop = ReuseBuildEvidenceVerifier.InoProShopBackendId;

    private readonly string _root;

    public InovanceReuseEvidenceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "plcmcp-evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Temporary test data; a locked file must not fail the test run.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- AutoShop positive

    [Fact]
    public async Task AutoShop_VerifiesCompleteSyntheticEvidence()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        Assert.True(evidence.Success, evidence.Message);
        Assert.True(evidence.CompletionObserved);
        Assert.Equal(0, evidence.ErrorCount);
        Assert.Equal(5, evidence.Artifacts.Count);
        Assert.Contains(evidence.Artifacts, a => a.RelativePath == "out/project/Output.prg" && a.Sha256 == fixture.OutputSha);
        Assert.Contains(evidence.Artifacts, a => a.RelativePath == "out/project/ProgInfo.dat" && a.Sha256 == fixture.ProgInfoSha);
        Assert.Contains(evidence.Artifacts, a => a.RelativePath == "out/compiled-project.zip" && a.Sha256 == fixture.ArchiveSha);
        Assert.Contains(evidence.Artifacts, a => a.RelativePath == "out/logs/pass-01.log" && a.Length > 0);
        Assert.Contains(evidence.Artifacts, a => a.RelativePath == "out/logs/pass-02.log" && a.Length > 0);
        var warning = Assert.Single(evidence.Diagnostics);
        Assert.Equal("warning", warning.Severity);
        Assert.Equal("unused variable", warning.Message);
    }

    [Fact]
    public async Task AutoShop_AcceptsRelativeProjectPathInsideRoot()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            r["project"] = "out/project";
            r["archive"] = "out/compiled-project.zip";
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        Assert.True(evidence.Success, evidence.Message);
    }

    // ---------------------------------------------------------------- AutoShop gates

    [Fact]
    public async Task AutoShop_RejectsUpstreamNotOk()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            r["ok"] = false;
            r["error"] = new Dictionary<string, object?>
            {
                ["code"] = "native_compile_failed",
                ["message"] = "原厂编译器报错。",
            };
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_not_ok");
        Assert.Contains("native_compile_failed", evidence.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoShop_RejectsNativeCompiledFalse()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["native_compiled"] = false);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_not_native_compiled");
    }

    [Fact]
    public async Task AutoShop_RejectsSourceChanged()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["source_unchanged"] = false);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_source_changed");
    }

    [Fact]
    public async Task AutoShop_RejectsConfigurationChanged()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["configuration_unchanged"] = false);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_configuration_changed");
    }

    [Fact]
    public async Task AutoShop_RejectsNonZeroPassReturnCode()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            var passes = (object[])r["passes"]!;
            ((Dictionary<string, object?>)passes[1])["returncode"] = 3;
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_pass_returncode");
    }

    [Fact]
    public async Task AutoShop_RejectsFinalPassWithMissingBlocks()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            var passes = (object[])r["passes"]!;
            ((Dictionary<string, object?>)passes[1])["missing_blocks"] = new[] { "SUB.compile" };
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_blocks_missing");
    }

    [Fact]
    public async Task AutoShop_RejectsUnknownMissingBlock()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            var passes = (object[])r["passes"]!;
            ((Dictionary<string, object?>)passes[0])["missing_blocks"] = new[] { "GHOST.compile" };
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_missing_blocks_unknown");
    }

    [Fact]
    public async Task AutoShop_RejectsUnstableOutputHash()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            var passes = (object[])r["passes"]!;
            ((Dictionary<string, object?>)passes[0])["output_sha256"] = new string('b', 64);
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_output_unstable");
    }

    [Fact]
    public async Task AutoShop_RejectsSinglePass()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            var passes = (object[])r["passes"]!;
            r["passes"] = new[] { passes[1] };
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_passes_insufficient");
    }

    [Fact]
    public async Task AutoShop_RejectsNullPassOutputHash()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            var passes = (object[])r["passes"]!;
            ((Dictionary<string, object?>)passes[0])["output_sha256"] = null;
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_output_unstable");
    }

    [Fact]
    public async Task AutoShop_RejectsErrorDiagnosticAndReportsErrorCount()
    {
        var fixture = CreateAutoShopArtifacts(2, "diagnostic op=1 level=1 page=0 text=block MAIN.LD line 3");
        var report = AutoShopReport(fixture, r => r["diagnostics"] = new object[]
        {
            new Dictionary<string, object?> { ["severity"] = "error", ["text"] = "block MAIN.LD line 3" },
            new Dictionary<string, object?> { ["severity"] = "warning", ["text"] = "unused variable" },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_diagnostics_error");
        Assert.Equal(1, evidence.ErrorCount);
        Assert.Equal(2, evidence.Diagnostics.Count);
    }

    [Fact]
    public async Task AutoShop_RejectsFatalDiagnostic()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["diagnostics"] = new object[]
        {
            new Dictionary<string, object?> { ["severity"] = "fatal", ["text"] = "host crashed" },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "diagnostics_fatal");
    }

    [Fact]
    public async Task AutoShop_RejectsUnrecognizedSeverity()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["diagnostics"] = new object[]
        {
            new Dictionary<string, object?> { ["severity"] = "critical", ["text"] = "opaque" },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "diagnostics_severity_unknown");
    }

    [Fact]
    public async Task AutoShop_RejectsMissingDiagnosticsArray()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r.Remove("diagnostics"));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "report_field_missing");
    }

    [Fact]
    public async Task AutoShop_RejectsMissingOutputPrgFile()
    {
        var fixture = CreateAutoShopArtifacts();
        File.Delete(Path.Combine(fixture.ProjectDirectory, "Output.prg"));
        var report = AutoShopReport(fixture);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "artifact_missing");
    }

    [Fact]
    public async Task AutoShop_RejectsOutputPrgHashMismatch()
    {
        var fixture = CreateAutoShopArtifacts();
        // Simulate a half-written / replaced program after the report was produced.
        File.WriteAllBytes(Path.Combine(fixture.ProjectDirectory, "Output.prg"), Encoding.ASCII.GetBytes("H3U-OUTPUT-BYTE"));
        var report = AutoShopReport(fixture);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "artifact_hash_mismatch");
    }

    [Fact]
    public async Task AutoShop_RejectsOutputPrgMissingFromGeneratedManifest()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["generated"] = new Dictionary<string, object?>
        {
            ["ProgInfo.dat"] = fixture.ProgInfoSha,
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_output_prg_not_generated");
    }

    [Fact]
    public async Task AutoShop_RejectsArchiveHashMismatch()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["archive_sha256"] = new string('c', 64));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "artifact_hash_mismatch");
    }

    [Fact]
    public async Task AutoShop_RejectsArchivePathWithoutHash()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r.Remove("archive_sha256"));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_archive_sha256_missing");
    }

    [Fact]
    public async Task AutoShop_RejectsArchiveHashWithoutPath()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r.Remove("archive"));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_archive_missing");
    }

    [Fact]
    public async Task AutoShop_RejectsProjectOutsideRoot()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["project"] = @"C:\Windows");

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "path_outside_root");
    }

    [Fact]
    public async Task AutoShop_RejectsTraversalInProjectPath()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["project"] = "out/../out/project");

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "path_traversal");
    }

    [Fact]
    public async Task AutoShop_RejectsTraversalInGeneratedName()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            r["generated"] = new Dictionary<string, object?>
            {
                ["Output.prg"] = fixture.OutputSha,
                ["../escape.prg"] = fixture.OutputSha,
            };
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "path_traversal");
    }

    [Fact]
    public async Task AutoShop_RejectsJunctionInsideRoot()
    {
        var outside = Path.Combine(Path.GetTempPath(), "plcmcp-evidence-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var junction = Path.Combine(_root, "out", "linked-project");
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "out"));
            var outsideOutput = Path.Combine(outside, "Output.prg");
            File.WriteAllBytes(outsideOutput, Encoding.ASCII.GetBytes("OUTSIDE-BYTES"));
            var outsideSha = Sha256Hex(File.ReadAllBytes(outsideOutput));

            if (!TryCreateJunction(junction, outside))
            {
                // Junction creation is unavailable on this host; not an evidence-verifier failure.
                return;
            }

            var fixture = CreateAutoShopArtifacts();
            var report = AutoShopReport(fixture, r =>
            {
                r["project"] = junction;
                r["generated"] = new Dictionary<string, object?> { ["Output.prg"] = outsideSha };
            });

            var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

            AssertFailure(evidence, "path_link_rejected");
        }
        finally
        {
            try
            {
                if (Directory.Exists(junction))
                {
                    Directory.Delete(junction);
                }
            }
            catch (IOException)
            {
            }

            try
            {
                Directory.Delete(outside, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task AutoShop_RejectsBlockCoverageMismatch()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["fresh_block_coverage"] = 3);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_block_coverage_mismatch");
    }

    [Fact]
    public async Task AutoShop_RejectsDuplicateBlocks()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            r["blocks"] = new[] { "MAIN.LD", "main.ld" };
            r["fresh_block_coverage"] = 2;
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_block_coverage_ambiguous");
    }

    [Fact]
    public async Task AutoShop_RejectsOversizedPassList()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            var passes = new List<object>();
            for (var i = 0; i < 257; i++)
            {
                passes.Add(new Dictionary<string, object?>
                {
                    ["pass"] = i + 1,
                    ["returncode"] = 0,
                    ["missing_blocks"] = Array.Empty<string>(),
                    ["output_sha256"] = fixture.OutputSha,
                });
            }

            r["passes"] = passes.ToArray();
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "report_limit_exceeded");
    }

    [Fact]
    public async Task AutoShop_RejectsAmbiguousDuplicateProperty()
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["OK"] = false,
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, Parse(json), _root);

        AssertFailure(evidence, "report_ambiguous_property");
    }

    // ---------------------------------------------------------------- shared report gates

    [Fact]
    public async Task Verifier_RejectsUnknownBackend()
    {
        var report = Parse("{\"ok\":true}");

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync("gxworks3", report, _root);

        AssertFailure(evidence, "unsupported_backend");
        Assert.Empty(evidence.Artifacts);
    }

    [Fact]
    public async Task Verifier_RejectsNonObjectReport()
    {
        var report = Parse("[{\"ok\":true}]");

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "report_not_object");
    }

    [Fact]
    public async Task Verifier_RejectsDefaultJsonElement()
    {
        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, default, _root);

        AssertFailure(evidence, "report_not_object");
    }

    [Fact]
    public async Task Verifier_PropagatesCancellation()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root, cts.Token));
    }

    [Fact]
    public async Task Verifier_RejectsMissingArtifactRoot()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture);
        var missingRoot = Path.Combine(_root, "does-not-exist");

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, missingRoot);

        AssertFailure(evidence, "artifact_root_missing");
    }

    // ---------------------------------------------------------------- InoProShop

    [Fact]
    public async Task InoProShop_VerifiesCompleteSyntheticEvidence()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var map = CreateInoProShopArtifact("work/build/application.map", "MAP-CONTENT");
        var report = InoProShopReport(app, map);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        Assert.True(evidence.Success, evidence.Message);
        Assert.True(evidence.CompletionObserved);
        Assert.Equal(0, evidence.ErrorCount);
        Assert.Equal(2, evidence.Artifacts.Count);
        Assert.Contains(evidence.Artifacts, a => a.RelativePath == app.RelativePath && a.Sha256 == app.Sha256 && a.Length == app.Length);
        Assert.Equal(3, evidence.Diagnostics.Count);
    }

    [Fact]
    public async Task InoProShop_AcceptsArtifactManifestAlias()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r =>
        {
            var artifacts = r["artifacts"];
            r.Remove("artifacts");
            r["artifactManifest"] = artifacts;
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        Assert.True(evidence.Success, evidence.Message);
        Assert.Single(evidence.Artifacts);
    }

    [Fact]
    public async Task InoProShop_RejectsCompletionNotObserved()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r => r["completionObserved"] = false);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "inoproshop_completion_not_observed");
        Assert.False(evidence.CompletionObserved);
    }

    [Fact]
    public async Task InoProShop_RejectsMissingCompletionFlag()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r => r.Remove("completionObserved"));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "report_field_missing");
    }

    [Fact]
    public async Task InoProShop_RejectsDiagnosticsIncomplete()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r => r["diagnosticsComplete"] = false);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "inoproshop_diagnostics_incomplete");
    }

    [Fact]
    public async Task InoProShop_RejectsNonZeroErrorCount()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r =>
        {
            r["errorCount"] = 1;
            r["diagnostics"] = new object[]
            {
                new Dictionary<string, object?> { ["severity"] = "error", ["message"] = "C0032: unknown type" },
            };
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "inoproshop_error_count_nonzero");
        Assert.Equal(1, evidence.ErrorCount);
    }

    [Fact]
    public async Task InoProShop_RejectsErrorCountMismatch()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r =>
        {
            r["errorCount"] = 0;
            r["diagnostics"] = new object[]
            {
                new Dictionary<string, object?> { ["severity"] = "error", ["message"] = "hidden error" },
            };
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "inoproshop_error_count_mismatch");
    }

    [Fact]
    public async Task InoProShop_RejectsFatalDiagnostic()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r => r["diagnostics"] = new object[]
        {
            new Dictionary<string, object?> { ["severity"] = "fatal", ["message"] = "script engine died" },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "diagnostics_fatal");
    }

    [Fact]
    public async Task InoProShop_RejectsUnrecognizedSeverity()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r => r["diagnostics"] = new object[]
        {
            new Dictionary<string, object?> { ["severity"] = "severe", ["message"] = "opaque" },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "diagnostics_severity_unknown");
    }

    [Fact]
    public async Task InoProShop_RejectsLogsWithoutArtifactManifest()
    {
        var report = InoProShopReport(null, null, r =>
        {
            r.Remove("artifacts");
            r["logs"] = new[] { "work/build/compile.log" };
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "inoproshop_artifacts_missing");
    }

    [Fact]
    public async Task InoProShop_RejectsEmptyArtifactManifest()
    {
        var report = InoProShopReport(null, null, r => r["artifacts"] = Array.Empty<object>());

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "inoproshop_artifacts_missing");
    }

    [Fact]
    public async Task InoProShop_RejectsMissingArtifactFile()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null);
        File.Delete(Path.Combine(_root, "work", "build", "application.app"));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "artifact_missing");
    }

    [Fact]
    public async Task InoProShop_RejectsArtifactHashMismatch()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null);
        // Same length, different bytes: only the content hash can catch this.
        File.WriteAllBytes(Path.Combine(_root, "work", "build", "application.app"), Encoding.ASCII.GetBytes("XODESYS-BUILD-OUTPUT"));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "artifact_hash_mismatch");
    }

    [Fact]
    public async Task InoProShop_RejectsHalfWrittenArtifact()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null);
        // The report describes the complete artifact; only part of it reached the disk.
        File.WriteAllBytes(Path.Combine(_root, "work", "build", "application.app"), Encoding.ASCII.GetBytes("CODESYS"));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "artifact_length_mismatch");
    }

    [Fact]
    public async Task InoProShop_RejectsZeroLengthArtifact()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", string.Empty);
        var report = InoProShopReport(app, null);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "artifact_empty");
    }

    [Fact]
    public async Task InoProShop_RejectsArtifactTraversalPath()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r => r["artifacts"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["relativePath"] = "../outside.app",
                ["length"] = app.Length,
                ["sha256"] = app.Sha256,
            },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "path_traversal");
    }

    [Fact]
    public async Task InoProShop_RejectsAbsoluteArtifactOutsideRoot()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r => r["artifacts"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["relativePath"] = @"C:\Windows\notepad.exe",
                ["length"] = app.Length,
                ["sha256"] = app.Sha256,
            },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "path_outside_root");
    }

    [Fact]
    public async Task InoProShop_RejectsArtifactWithoutSha256()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r => r["artifacts"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["relativePath"] = app.RelativePath,
                ["length"] = app.Length,
            },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "report_field_missing");
    }

    // ---------------------------------------------------------------- tolerated report shapes

    [Fact]
    public async Task InoProShop_AcceptsArtifactWithoutDeclaredLength()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var report = InoProShopReport(app, null, r => r["artifacts"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["relativePath"] = app.RelativePath,
                ["sha256"] = app.Sha256,
            },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        Assert.True(evidence.Success, evidence.Message);
        var artifact = Assert.Single(evidence.Artifacts);
        Assert.Equal(app.Length, artifact.Length);
    }

    [Fact]
    public async Task AutoShop_RejectsOmittedBlockList()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r =>
        {
            r.Remove("blocks");
            r.Remove("fresh_block_coverage");
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_blocks_not_declared");
    }

    [Fact]
    public async Task AutoShop_RejectsOmittedBlockCoverage()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r.Remove("fresh_block_coverage"));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_block_coverage_missing");
    }

    // ---------------------------------------------------------------- AutoShop pass logs

    [Fact]
    public async Task AutoShop_RejectsNonAdjacentStablePasses()
    {
        var fixture = CreateAutoShopArtifacts(passCount: 3);
        var report = AutoShopReport(fixture, r => r["passes"] = new object[]
        {
            // A, B, A: two passes reproduce the published hash, but they are not adjacent, so the
            // vendor output never converged (upstream compares each pass with its predecessor).
            Pass(1, fixture.OutputSha, "SUB.compile"),
            Pass(2, new string('b', 64)),
            Pass(3, fixture.OutputSha),
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_output_unstable");
    }

    [Fact]
    public async Task AutoShop_RejectsMissingPassLog()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture);
        File.Delete(PassLogPath(1));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_pass_log_missing");
    }

    [Fact]
    public async Task AutoShop_RejectsPassLogWithoutCompletionMarker()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture);
        File.WriteAllText(
            PassLogPath(2),
            "native_start_return=0\ndiagnostic op=1324 level=3 page=0 text=unused variable\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_pass_log_incomplete");
    }

    [Fact]
    public async Task AutoShop_RejectsPassLogWithDirtyCompletionMarker()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture);
        File.WriteAllText(
            PassLogPath(2),
            "native_start_return=0\ndiagnostic op=1324 level=3 page=0 text=unused variable\ncompile_finished w=2 l=1\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_pass_log_incomplete");
    }

    [Fact]
    public async Task AutoShop_RejectsUnknownDiagnosticLevel()
    {
        var fixture = CreateAutoShopArtifacts(2, "diagnostic op=9 level=7 page=0 text=opaque level");
        var report = AutoShopReport(fixture);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_diagnostic_level_unknown");
    }

    [Fact]
    public async Task AutoShop_RejectsMalformedDiagnosticLine()
    {
        var fixture = CreateAutoShopArtifacts(2, "diagnostic op=1 level=3 text=missing page field");
        var report = AutoShopReport(fixture);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_pass_log_parse");
    }

    [Fact]
    public async Task AutoShop_RejectsReportDiagnosticMissingFromLog()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["diagnostics"] = new object[]
        {
            new Dictionary<string, object?> { ["severity"] = "warning", ["text"] = "unused variable" },
            new Dictionary<string, object?> { ["severity"] = "warning", ["text"] = "ghost warning" },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_diagnostics_mismatch");
    }

    [Fact]
    public async Task AutoShop_RejectsLogDiagnosticMissingFromReport()
    {
        var fixture = CreateAutoShopArtifacts(2, "diagnostic op=7 level=3 page=0 text=log only warning");
        var report = AutoShopReport(fixture);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_diagnostics_mismatch");
    }

    [Fact]
    public async Task AutoShop_RejectsDestinationOutsideRoot()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["destination"] = @"C:\Windows");

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "path_outside_root");
    }

    [Fact]
    public async Task AutoShop_RejectsDestinationNotContainingProject()
    {
        var fixture = CreateAutoShopArtifacts();
        var report = AutoShopReport(fixture, r => r["destination"] = "out/logs");

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(AutoShop, report, _root);

        AssertFailure(evidence, "autoshop_destination_mismatch");
    }

    [Fact]
    public async Task InoProShop_RejectsDiagnosticsOnlyJsonArtifact()
    {
        // The offline driver publishes exactly one artifact: a diagnostics summary as JSON, with
        // nativeCompiled=false. A matching hash must not turn that into a native build.
        var evidenceFile = CreateInoProShopArtifact("work/build/compile-evidence.json", "{\"diagnostics\":[]}");
        var report = InoProShopReport(evidenceFile, null);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "inoproshop_build_artifact_missing");
        Assert.Contains("diagnostics JSON", evidence.Message, StringComparison.Ordinal);
        // The declared file is still re-measured; it just cannot stand for a compile.
        Assert.Single(evidence.Artifacts);
    }

    [Fact]
    public async Task InoProShop_RejectsAdjunctArtifactsOnly()
    {
        var json = CreateInoProShopArtifact("work/build/compile-evidence.json", "{\"diagnostics\":[]}");
        var log = CreateInoProShopArtifact("work/build/compile.log", "Compiler started");
        var map = CreateInoProShopArtifact("work/build/application.map", "MAP-CONTENT");
        var report = InoProShopReport(null, null, r => r["artifacts"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["relativePath"] = json.RelativePath,
                ["length"] = json.Length,
                ["sha256"] = json.Sha256,
            },
            new Dictionary<string, object?>
            {
                ["relativePath"] = log.RelativePath,
                ["length"] = log.Length,
                ["sha256"] = log.Sha256,
            },
            new Dictionary<string, object?>
            {
                ["relativePath"] = map.RelativePath,
                ["length"] = map.Length,
                ["sha256"] = map.Sha256,
            },
        });

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        AssertFailure(evidence, "inoproshop_build_artifact_missing");
        Assert.Equal(3, evidence.Artifacts.Count);
    }

    [Fact]
    public async Task InoProShop_AcceptsGenuineArtifactAlongsideDiagnosticsJson()
    {
        var app = CreateInoProShopArtifact("work/build/application.app", "CODESYS-BUILD-OUTPUT");
        var json = CreateInoProShopArtifact("work/build/compile-evidence.json", "{\"diagnostics\":[]}");
        var report = InoProShopReport(app, json);

        var evidence = await ReuseBuildEvidenceVerifier.VerifyAsync(InoProShop, report, _root);

        Assert.True(evidence.Success, evidence.Message);
        Assert.Equal(2, evidence.Artifacts.Count);
        Assert.Contains(evidence.Artifacts, a => a.RelativePath == app.RelativePath);
        Assert.Contains(evidence.Artifacts, a => a.RelativePath == json.RelativePath);
    }

    // ---------------------------------------------------------------- fixtures

    private static void AssertFailure(ReuseBuildEvidence evidence, string expectedCode)
    {
        Assert.False(evidence.Success);
        Assert.StartsWith(expectedCode + ":", evidence.Message, StringComparison.Ordinal);
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string Sha256Hex(byte[] bytes)
    {
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var startInfo = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(10_000);
            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private AutoShopFixture CreateAutoShopArtifacts(int passCount = 2, params string[] extraLogLines)
    {
        var projectDirectory = Path.Combine(_root, "out", "project");
        Directory.CreateDirectory(projectDirectory);
        var outputSha = WriteBytes(Path.Combine(projectDirectory, "Output.prg"), "H3U-OUTPUT-BYTES");
        var progInfoSha = WriteBytes(Path.Combine(projectDirectory, "ProgInfo.dat"), "PROG-INFO");
        var archivePath = Path.Combine(_root, "out", "compiled-project.zip");
        var archiveSha = WriteBytes(archivePath, "PK-ARCHIVE-BYTES");
        Directory.CreateDirectory(Path.Combine(_root, "out", "logs"));
        for (var pass = 1; pass <= passCount; pass++)
        {
            WritePassLog(pass, extraLogLines);
        }

        return new AutoShopFixture(projectDirectory, outputSha, progInfoSha, archivePath, archiveSha);
    }

    /// <summary>
    /// Writes one synthetic vendor pass log: the completion marker upstream demands
    /// (<c>compile_finished w=2 l=0</c>) plus the level 3 warning the synthetic report publishes.
    /// </summary>
    private void WritePassLog(int pass, params string[] extraLines)
    {
        var lines = new List<string>
        {
            "mfc_app_constructed=1",
            "native_start_return=0",
            "diagnostic op=1324 level=3 page=0 text=unused variable",
        };
        lines.AddRange(extraLines);
        lines.Add("compile_finished w=2 l=0");
        File.WriteAllText(
            PassLogPath(pass),
            string.Join("\n", lines) + "\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private string PassLogPath(int pass)
    {
        return Path.Combine(_root, "out", "logs", "pass-" + pass.ToString("00", CultureInfo.InvariantCulture) + ".log");
    }

    private static string WriteBytes(string fullPath, string content)
    {
        var bytes = Encoding.ASCII.GetBytes(content);
        File.WriteAllBytes(fullPath, bytes);
        return Sha256Hex(bytes);
    }

    private static Dictionary<string, object?> Pass(int number, string? outputSha, params string[] missingBlocks)
    {
        return new Dictionary<string, object?>
        {
            ["pass"] = number,
            ["returncode"] = 0,
            ["missing_blocks"] = missingBlocks,
            ["output_sha256"] = outputSha,
        };
    }

    private static JsonElement AutoShopReport(AutoShopFixture fixture, Action<Dictionary<string, object?>>? configure = null)
    {
        var report = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["native_compiled"] = true,
            ["tool"] = "native_compile_copy",
            ["source"] = Path.GetFullPath(Path.Combine(fixture.ProjectDirectory, "..", "..", "source")),
            ["destination"] = Path.GetDirectoryName(fixture.ProjectDirectory),
            ["blocks"] = new[] { "MAIN.LD", "SUB.LD" },
            ["passes"] = new object[]
            {
                Pass(1, fixture.OutputSha, "SUB.compile"),
                Pass(2, fixture.OutputSha),
            },
            ["diagnostics"] = new object[]
            {
                new Dictionary<string, object?> { ["severity"] = "warning", ["text"] = "unused variable" },
            },
            ["strategy"] = "fresh-cache-coverage-and-stable-link",
            ["source_unchanged"] = true,
            ["configuration_unchanged"] = true,
            ["fresh_block_coverage"] = 2,
            ["output_sha256"] = fixture.OutputSha,
            ["generated"] = new Dictionary<string, object?>
            {
                ["Output.prg"] = fixture.OutputSha,
                ["ProgInfo.dat"] = fixture.ProgInfoSha,
            },
            ["project"] = fixture.ProjectDirectory,
            ["archive"] = fixture.ArchivePath,
            ["archive_sha256"] = fixture.ArchiveSha,
        };

        configure?.Invoke(report);
        return Parse(JsonSerializer.Serialize(report));
    }

    private (string RelativePath, long Length, string Sha256) CreateInoProShopArtifact(string relativePath, string content)
    {
        var full = Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var bytes = Encoding.ASCII.GetBytes(content);
        File.WriteAllBytes(full, bytes);
        return (relativePath, bytes.Length, Sha256Hex(bytes));
    }

    private static JsonElement InoProShopReport(
        (string RelativePath, long Length, string Sha256)? primary,
        (string RelativePath, long Length, string Sha256)? secondary,
        Action<Dictionary<string, object?>>? configure = null)
    {
        var artifacts = new List<object>();
        if (primary is { } first)
        {
            artifacts.Add(new Dictionary<string, object?>
            {
                ["relativePath"] = first.RelativePath,
                ["length"] = first.Length,
                ["sha256"] = first.Sha256,
            });
        }

        if (secondary is { } second)
        {
            artifacts.Add(new Dictionary<string, object?>
            {
                ["relativePath"] = second.RelativePath,
                ["length"] = second.Length,
                ["sha256"] = second.Sha256,
            });
        }

        var report = new Dictionary<string, object?>
        {
            ["operation"] = "compile",
            ["projectPath"] = Path.Combine(Path.GetTempPath(), "plcmcp-work", "sample.project"),
            ["completionObserved"] = true,
            ["diagnosticsComplete"] = true,
            ["diagnostics"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["severity"] = "warning",
                    ["message"] = "unused variable 'x'",
                    ["file"] = "MAIN.st",
                    ["line"] = 12,
                    ["rawDiagnostic"] = "warning C0046: unused variable",
                },
                new Dictionary<string, object?> { ["severity"] = "info", ["message"] = "compile finished" },
                // The offline driver labels textual messages "text"; it must not look like an error.
                new Dictionary<string, object?> { ["severity"] = "text", ["message"] = "build started", ["line"] = null },
            },
            ["errorCount"] = 0,
            ["artifacts"] = artifacts.ToArray(),
        };

        configure?.Invoke(report);
        return Parse(JsonSerializer.Serialize(report));
    }

    private sealed record AutoShopFixture(
        string ProjectDirectory,
        string OutputSha,
        string ProgInfoSha,
        string ArchivePath,
        string ArchiveSha);
}
