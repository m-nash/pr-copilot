// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxStoreMaintenanceTests
{
    [Fact]
    public void DeduplicateSignalBodiesShrinksExistingBloatAndBumpsVersion()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = InboxStoreTests.CreateStore(workspace);
        var body = new string('x', 1000);
        var bloated = Enumerable.Range(1, 24).Select(index => new InboxSignal
        {
            Id = $"mention:c1:owner/team-{index:D2}", Revision = "shared", Kind = InboxSignalKind.Uncertain,
            CreatedAt = InboxStoreTests.Now, Url = "https://github.com/owner/repo/pull/42",
            Actor = "author", Target = $"owner/team-{index:D2}", Body = body
        }).ToList();
        var evidence = InboxStoreTests.Evidence() with { Signals = bloated };
        var before = store.UpsertEvidence(evidence, InboxStoreTests.Now)!;
        Assert.Equal(24, before.Signals.Count(s => s.Body == body));

        var results = store.DeduplicateSignalBodies();

        var result = Assert.Single(results);
        Assert.Equal(before.Id, result.ItemId);
        Assert.True(result.AfterBytes < result.BeforeBytes);
        var after = store.GetItem(before.Id);
        Assert.Equal(before.Version + 1, after.Version);
        Assert.Single(after.Signals, s => s.Body == body);
        Assert.Equal(23, after.Signals.Count(s => s.Body == ""));
        // Identity (Id/Revision/Key) is untouched — only Body changed.
        Assert.Equal(before.Signals.Select(s => s.Key).OrderBy(k => k), after.Signals.Select(s => s.Key).OrderBy(k => k));
        Assert.Equal(before.Evidence.Signals.Count, after.Evidence.Signals.Count);
        Assert.Single(after.Evidence.Signals, s => s.Body == body);
    }

    [Fact]
    public void DeduplicateSignalBodiesIsIdempotentAndSkipsUnaffectedItems()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = InboxStoreTests.CreateStore(workspace);
        var clean = InboxStoreTests.Ready(store);

        Assert.Empty(store.DeduplicateSignalBodies());
        Assert.Equal(clean.Version, store.GetItem(clean.Id).Version);
    }

    [Fact]
    public void VacuumReclaimsDiskSpaceAfterShrinkingStoredData()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = InboxStoreTests.CreateStore(workspace);
        var body = new string('x', 50_000);
        for (var i = 1; i <= 20; i++)
        {
            var signals = Enumerable.Range(1, 10).Select(index => new InboxSignal
            {
                Id = $"mention:c{i}:owner/team-{index:D2}", Revision = $"shared-{i}", Kind = InboxSignalKind.Uncertain,
                CreatedAt = InboxStoreTests.Now, Url = "https://github.com/owner/repo/pull/42",
                Actor = "author", Target = $"owner/team-{index:D2}", Body = body
            }).ToList();
            store.UpsertEvidence(InboxStoreTests.Evidence($"item-{i}") with { Signals = signals }, InboxStoreTests.Now);
        }
        var dbPath = Path.Combine(store.ProfileDirectory, "queue.db");
        store.DeduplicateSignalBodies();
        var beforeVacuum = new FileInfo(dbPath).Length;

        store.Vacuum();

        Assert.True(new FileInfo(dbPath).Length < beforeVacuum);
    }}
