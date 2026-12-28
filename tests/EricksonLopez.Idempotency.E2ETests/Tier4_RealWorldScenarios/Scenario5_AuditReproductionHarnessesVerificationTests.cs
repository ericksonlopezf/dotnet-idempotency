// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;
using EricksonLopez.Idempotency.Auditing.Reproductions.Concurrency;
using EricksonLopez.Idempotency.Auditing.Reproductions.Failures;
using EricksonLopez.Idempotency.Auditing.Reproductions.Performance;
using EricksonLopez.Idempotency.Auditing.Reproductions.Security;
using Xunit;

namespace EricksonLopez.Idempotency.E2ETests.Tier4_RealWorldScenarios;

public sealed class Scenario5_AuditReproductionHarnessesVerificationTests
{
    [Fact]
    public async Task SecurityRedTeamReproductionHarness_AllVectors_VerifyCleanly()
    {
        await SecurityRedTeamReproductionHarness.RunAllAsync();
    }

    [Fact]
    public async Task Concurrency10kStressHarness_AllMatrixAndMultiInstanceVectors_VerifyCleanly()
    {
        await Concurrency10kStressHarness.RunAllMatrixAsync();
    }

    [Fact]
    public async Task FailureAndChaosReproductionHarness_AllVectors_VerifyCleanly()
    {
        await FailureAndChaosReproductionHarness.RunAllAsync();
    }

    [Fact]
    public void PerformanceAndCardinalityHarness_AllVectors_VerifyCleanly()
    {
        PerformanceAndCardinalityHarness.RunAll();
    }
}
