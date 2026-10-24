using Itarsh.Core.Scanning;
using Xunit;

namespace Itarsh.Tests;

public sealed class ScanPlannerTests
{
    [Fact]
    public void Plan_AddsUnknownFiles()
    {
        var plan = ScanPlanner.Plan([], [TestFiles.File("a.pdf")], complete: true);

        Assert.Equal(1, plan.Added);
        Assert.Empty(plan.Missing);
        Assert.Equal(1, plan.Found);
        Assert.True(plan.Complete);
    }

    [Fact]
    public void Plan_LeavesUnchangedFilesUntouched()
    {
        var existing = TestFiles.Existing("a.pdf");

        var plan = ScanPlanner.Plan([existing], [TestFiles.File("a.pdf")], complete: true);

        Assert.Empty(plan.Changes);
        Assert.Equal(1, plan.Unchanged);
        Assert.Empty(plan.Missing);
    }

    [Fact]
    public void Plan_BumpsContentVersionWhenSizeChanges()
    {
        var existing = TestFiles.Existing("a.pdf", size: 100, contentVersion: 4);

        var plan = ScanPlanner.Plan([existing], [TestFiles.File("a.pdf", size: 200)], complete: true);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(ScanChangeKind.Updated, change.Kind);
        Assert.Equal(existing.Id, change.Id);
        Assert.Equal(5, change.ContentVersion);
        Assert.Empty(plan.Missing);
    }

    [Fact]
    public void Plan_BumpsContentVersionWhenModifiedTimeChanges()
    {
        var existing = TestFiles.Existing("a.pdf", modifiedUtc: DateTimeOffset.UnixEpoch);
        var found = TestFiles.File("a.pdf", modifiedUtc: DateTimeOffset.UnixEpoch.AddMinutes(5));

        var plan = ScanPlanner.Plan([existing], [found], complete: true);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(ScanChangeKind.Updated, change.Kind);
        Assert.Equal(1, change.ContentVersion);
    }

    [Fact]
    public void Plan_DoesNotConfirmAbsencesAfterIncompleteScan()
    {
        var existing = TestFiles.Existing("a.pdf");

        var plan = ScanPlanner.Plan([existing], [], complete: false);

        Assert.Empty(plan.Missing);
        Assert.False(plan.Complete);
    }

    [Fact]
    public void Plan_ConfirmsAbsencesAfterCompleteScan()
    {
        var existing = TestFiles.Existing("a.pdf");

        var plan = ScanPlanner.Plan([existing], [], complete: true);

        Assert.Equal(existing.Id, Assert.Single(plan.Missing));
    }

    [Fact]
    public void Plan_PreservesIdWhenIdentityMovesPath()
    {
        var existing = TestFiles.Existing("viejos/informe.pdf", identity: "vol:1a2b");
        var moved = TestFiles.File("nuevos/informe.pdf", identity: "vol:1a2b");

        var plan = ScanPlanner.Plan([existing], [moved], complete: true);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(ScanChangeKind.Renamed, change.Kind);
        Assert.Equal(existing.Id, change.Id);
        Assert.Equal(0, change.ContentVersion);
        Assert.Empty(plan.Missing);
    }

    [Fact]
    public void Plan_DoesNotMergeAmbiguousIdentities()
    {
        var first = TestFiles.Existing("a/copia.pdf", identity: "vol:1");
        var second = TestFiles.Existing("b/copia.pdf", identity: "vol:1");

        var plan = ScanPlanner.Plan([first, second], [TestFiles.File("c/copia.pdf", identity: "vol:1")], complete: true);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(ScanChangeKind.Added, change.Kind);
        Assert.Equal(2, plan.Missing.Count);
    }

    [Fact]
    public void Plan_PrefersPathOverIdentity()
    {
        var atPath = TestFiles.Existing("a.pdf", identity: "vol:1");
        var elsewhere = TestFiles.Existing("b.pdf", identity: "vol:2");
        var found = TestFiles.File("a.pdf", identity: "vol:2", size: 500);

        var plan = ScanPlanner.Plan([atPath, elsewhere], [found], complete: true);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(ScanChangeKind.Updated, change.Kind);
        Assert.Equal(atPath.Id, change.Id);
        Assert.Equal(elsewhere.Id, Assert.Single(plan.Missing));
    }

    [Fact]
    public void Plan_MatchesPathsIgnoringCaseAndDiacritics()
    {
        var existing = TestFiles.Existing("Documentos/Añoranza.pdf");

        var plan = ScanPlanner.Plan([existing], [TestFiles.File("documentos/anoranza.PDF")], complete: true);

        Assert.Empty(plan.Changes);
        Assert.Equal(1, plan.Unchanged);
    }
}
