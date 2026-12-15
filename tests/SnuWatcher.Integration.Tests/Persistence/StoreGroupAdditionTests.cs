using SnuWatcher.Application.Persistence;
using SnuWatcher.Core;
using Xunit;

namespace SnuWatcher.Integration.Tests.Persistence;

public sealed class StoreGroupAdditionTests
{
    [Fact]
    public async Task AddedSectionStartsItsOwnActivationWhileExistingMembersKeepTheirInitialization()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var (first, second, added) = (StoreFixture.Key("001"), StoreFixture.Key("002"), StoreFixture.Key("003"));
        var group = await CreateGroupAsync(fixture, first, second);
        await fixture.Store.CreateSubscriptionAsync(fixture.NewSection(added), default);
        var checkedBefore = await fixture.IssueAsync(first);
        await fixture.CommitAsync(fixture.Counts(checkedBefore, first, 119));
        group = (await fixture.Store.FindSubscriptionAsync(group.Id, default))!;

        var inflight = await fixture.IssueAsync(second, added);
        var preparedBefore = await fixture.PrepareAsync(fixture.Counts(inflight, added, 119));
        var updated = await fixture.Store.ChangeSubscriptionAsync(new AddSubscriptionSections(group.Id, group.DefinitionRevision,
            fixture.Clock.GetUtcNow(), [added]), default);

        Assert.Equal(group.DefinitionRevision + 1, updated.DefinitionRevision);
        Assert.Equal(group.ActivationGeneration, updated.ActivationGeneration);
        Assert.Equal(group.Members, updated.Members.Where(member => member.Key != added));
        var newMember = updated.Members.Single(member => member.Key == added);
        Assert.Equal(inflight.Token.Ordinal, newMember.ActivationWatermark);
        Assert.Null(newMember.InitializedByAttemptOrdinal);

        // A check prepared before the addition must re-prepare, and still cannot initialize the new member.
        Assert.Equal(CommitWriteStatus.VersionConflict, (await fixture.Store.TryCommitSectionAsync(preparedBefore, default)).Status);
        await fixture.CommitAsync(fixture.Counts(inflight, added, 119));
        await fixture.CommitAsync(fixture.Counts(inflight, second, 120));
        var afterInflight = (await fixture.Store.FindSubscriptionAsync(group.Id, default))!;
        Assert.Null(afterInflight.Members.Single(m => m.Key == added).InitializedByAttemptOrdinal);
        Assert.Equal(inflight.Token.Ordinal, afterInflight.Members.Single(m => m.Key == second).InitializedByAttemptOrdinal);

        var fresh = await fixture.IssueAsync(added);
        var result = await fixture.CommitAsync(fixture.Counts(fresh, added, 119));
        Assert.NotNull(result.Receipt!.EventId);
        var recipient = Assert.Single((await fixture.Store.ReadPendingDeliveriesAsync(20, default))
            .Single(delivery => delivery.EventId == result.Receipt.EventId).Trigger.Recipients);
        Assert.Equal(group.Id.ToString("N"), recipient.SubscriptionId);
        Assert.Equal(OpeningReason.InitialAvailability, recipient.Reason);

        await fixture.ReopenAsync();
        var stored = (await fixture.Store.FindSubscriptionAsync(group.Id, default))!;
        Assert.Equal(afterInflight.Members.Where(member => member.Key != added), stored.Members.Where(member => member.Key != added));
        Assert.Equal(fresh.Token.Ordinal, stored.Members.Single(member => member.Key == added).InitializedByAttemptOrdinal);
    }

    [Fact]
    public async Task StaleRevisionAndIdenticalResendConflictWithoutAddingRowsAndObservationReplayKeepsItsEvent()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var (first, added) = (StoreFixture.Key("001"), StoreFixture.Key("002"));
        var group = await CreateGroupAsync(fixture, first, StoreFixture.Key("009"));
        var issued = await fixture.IssueAsync(first);
        var prepared = await fixture.PrepareAsync(fixture.Counts(issued, first, 119));
        var original = await fixture.Store.TryCommitSectionAsync(prepared, default);
        var command = new AddSubscriptionSections(group.Id, group.DefinitionRevision, fixture.Clock.GetUtcNow(), [added]);

        var updated = await fixture.Store.ChangeSubscriptionAsync(command, default);
        await Assert.ThrowsAsync<StoreVersionConflictException>(() => fixture.Store.ChangeSubscriptionAsync(command, default));
        await Assert.ThrowsAsync<StoreVersionConflictException>(() => fixture.Store.ChangeSubscriptionAsync(
            new AddSubscriptionSections(group.Id, group.DefinitionRevision, fixture.Clock.GetUtcNow(), [StoreFixture.Key("003")]), default));

        var stored = (await fixture.Store.FindSubscriptionAsync(group.Id, default))!;
        Assert.Equal(updated.DefinitionRevision, stored.DefinitionRevision);
        Assert.Equal(3, stored.Members.Length);
        var replay = await fixture.Store.TryCommitSectionAsync(prepared, default);
        Assert.Equal(CommitWriteStatus.Replayed, replay.Status);
        Assert.Equal(original.Receipt!.EventId, replay.Receipt!.EventId);
    }

    [Fact]
    public async Task AdditionRequiresALiveGroupNewSameTermSectionsAndTheSectionBound()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var first = StoreFixture.Key("001");
        var group = await CreateGroupAsync(fixture, first, StoreFixture.Key("002"));
        var otherTerm = new SectionKey(2026, "U000200001", "U000300001", "F32.102", "003", "0");
        await Rejected(fixture, group, [first]);
        await Rejected(fixture, group, [otherTerm]);
        var section = await fixture.AddAsync(StoreFixture.Key("004"));
        await Rejected(fixture, section, [StoreFixture.Key("005")]);

        group = await fixture.Store.ChangeSubscriptionAsync(new PauseSubscription(group.Id, group.DefinitionRevision, fixture.Clock.GetUtcNow()), default);
        group = await fixture.Store.ChangeSubscriptionAsync(new AddSubscriptionSections(group.Id, group.DefinitionRevision,
            fixture.Clock.GetUtcNow(), [StoreFixture.Key("006")]), default);
        Assert.Equal(WatchStatus.Paused, group.Status);
        Assert.Equal(3, group.Members.Length);
        group = await fixture.Store.ChangeSubscriptionAsync(new RemoveSubscription(group.Id, group.DefinitionRevision, fixture.Clock.GetUtcNow()), default);
        await Rejected(fixture, group, [StoreFixture.Key("007")]);

        await fixture.Store.ChangeSubscriptionAsync(new RemoveSubscription(section.Id, section.DefinitionRevision, fixture.Clock.GetUtcNow()));
        var full = await fixture.Store.CreateSubscriptionAsync(new NewSubscription(Guid.NewGuid(), "Large", SubscriptionKind.Group,
            Enumerable.Range(0, PersistenceLimits.MaxSections - 1).Select(Numbered), true, null, fixture.Clock.GetUtcNow()), default);
        await Rejected(fixture, full, [Numbered(PersistenceLimits.MaxSections - 1), Numbered(PersistenceLimits.MaxSections)]);
        full = await fixture.Store.ChangeSubscriptionAsync(new AddSubscriptionSections(full.Id, full.DefinitionRevision,
            fixture.Clock.GetUtcNow(), [Numbered(PersistenceLimits.MaxSections - 1)]), default);
        Assert.Equal(PersistenceLimits.MaxSections, full.Members.Length);
    }

    [Fact]
    public async Task ActiveGroupAdditionOverGlobalLimitLeavesWatchAndCatalogRevisionIntact()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var group = await CreateGroupAsync(fixture, Numbered(0), Numbered(1));
        await CreateGroupAsync(fixture, Enumerable.Range(2, PersistenceLimits.MaxSections - 2).Select(Numbered).ToArray());
        var before = await fixture.Store.ReadWatchPageAsync();

        await Assert.ThrowsAsync<ActiveSectionLimitException>(() => fixture.Store.ChangeSubscriptionAsync(
            new AddSubscriptionSections(group.Id, group.DefinitionRevision, fixture.Clock.GetUtcNow(), [Numbered(PersistenceLimits.MaxSections)])));

        var stored = (await fixture.Store.FindSubscriptionAsync(group.Id))!;
        Assert.Equal(group.DefinitionRevision, stored.DefinitionRevision);
        Assert.Equal(group.Members.AsEnumerable(), stored.Members.AsEnumerable());
        Assert.Equal(before.CurrentCatalogRevision, (await fixture.Store.ReadWatchPageAsync()).CurrentCatalogRevision);
    }

    private static SectionKey Numbered(int index) => StoreFixture.Key((index % 1000).ToString("000"), $"G{index / 1000}.100");

    private static Task<SubscriptionSnapshot> CreateGroupAsync(StoreFixture fixture, params SectionKey[] keys) =>
        fixture.Store.CreateSubscriptionAsync(new NewSubscription(Guid.NewGuid(), "Any section", SubscriptionKind.Group,
            keys, true, null, fixture.Clock.GetUtcNow()), default);

    private static async Task Rejected(StoreFixture fixture, SubscriptionSnapshot watch, SectionKey[] keys)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.ChangeSubscriptionAsync(
            new AddSubscriptionSections(watch.Id, watch.DefinitionRevision, fixture.Clock.GetUtcNow(), keys), default));
        var stored = (await fixture.Store.FindSubscriptionAsync(watch.Id, default))!;
        Assert.Equal(watch.DefinitionRevision, stored.DefinitionRevision);
        Assert.True(watch.Members.ToHashSet().SetEquals(stored.Members));
    }
}
