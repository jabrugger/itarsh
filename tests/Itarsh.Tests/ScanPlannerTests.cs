using Itarsh.Core.Model;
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
    public void Plan_DoesNotMergeDifferentAccentsWithoutIdentity()
    {
        var existing = TestFiles.Existing("ano.pdf");

        var plan = ScanPlanner.Plan([existing], [TestFiles.File("año.pdf")], complete: true);

        Assert.Equal(ScanChangeKind.Added, Assert.Single(plan.Changes).Kind);
        Assert.Equal(existing.Id, Assert.Single(plan.Missing));
    }

    [Fact]
    public void Plan_DoesNotInferRenameFromSizeAndDate()
    {
        var existing = TestFiles.Existing("old.pdf", size: 120);
        var unrelated = TestFiles.File("unrelated.bin", size: 120);

        var plan = ScanPlanner.Plan([existing], [unrelated], complete: true);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(ScanChangeKind.Added, change.Kind);
        Assert.NotEqual(existing.Id, change.Id);
        Assert.Equal(existing.Id, Assert.Single(plan.Missing));
    }

    [Fact]
    public void Plan_PreservesIdWhenIdentityMovesPathAndAccentsChange()
    {
        var existing = TestFiles.Existing("ano.pdf", identity: "vol:9");
        var moved = TestFiles.File("año.pdf", identity: "vol:9");

        var plan = ScanPlanner.Plan([existing], [moved], complete: true);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(ScanChangeKind.Renamed, change.Kind);
        Assert.Equal(existing.Id, change.Id);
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
    public void Plan_UpdatesStoredPathForCaseOnlyRename()
    {
        var existing = TestFiles.Existing(Path.Combine("Documentos", "Añoranza.PDF"));

        var plan = ScanPlanner.Plan(
            [existing],
            [TestFiles.File(Path.Combine("documentos", "AÑORANZA.pdf"))],
            complete: true);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(ScanChangeKind.Renamed, change.Kind);
        Assert.Equal(existing.Id, change.Id);
        Assert.Equal(0, change.ContentVersion);
        Assert.Empty(plan.Missing);
    }

    [Fact]
    public void Plan_RestoresMissingFileWithoutBumpingContentVersion()
    {
        var existing = TestFiles.Existing("libro.pdf", contentVersion: 7, state: EntryState.Missing);

        var plan = ScanPlanner.Plan([existing], [TestFiles.File("libro.pdf")], complete: true);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(ScanChangeKind.Restored, change.Kind);
        Assert.Equal(existing.Id, change.Id);
        Assert.Equal(7, change.ContentVersion);
        Assert.Empty(plan.Missing);
    }

    [Fact]
    public void Plan_DoesNotReuseIdForHardLinkWhenOldPathStillExists()
    {
        var existing = TestFiles.Existing("alfa.pdf", identity: "vol:1");
        var planner = new ScanPlanner([existing], path => path == "alfa.pdf");

        var firstBatch = planner.PlanBatch([TestFiles.File("beta.pdf", identity: "vol:1")]);
        var secondBatch = planner.PlanBatch([TestFiles.File("alfa.pdf", identity: "vol:1")]);

        var added = Assert.Single(firstBatch.Changes);
        Assert.Equal(ScanChangeKind.Added, added.Kind);
        Assert.NotEqual(existing.Id, added.Id);

        Assert.Empty(secondBatch.Changes);
        Assert.Equal(1, secondBatch.Unchanged);
        Assert.Empty(planner.Complete(complete: true));
    }

    [Fact]
    public void Plan_RecordsIdentityCapturedForUnchangedFile()
    {
        var existing = TestFiles.Existing("libro.pdf");

        var plan = ScanPlanner.Plan(
            [existing],
            [TestFiles.File("libro.pdf", identity: "vol:5")],
            complete: true);

        Assert.Empty(plan.Changes);
        Assert.Equal(1, plan.Unchanged);
        var update = Assert.Single(plan.IdentityUpdates);
        Assert.Equal(existing.Id, update.Id);
        Assert.Equal("vol:5", update.Identity);
    }
}
