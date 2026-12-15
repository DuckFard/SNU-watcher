using System.Globalization;
using SnuWatcher.Application.Persistence;
using SnuWatcher.Core;
using Xunit;

namespace SnuWatcher.Integration.Tests.Persistence;

public sealed class StoreActiveSectionLimitTests
{
    private const int Limit = PersistenceLimits.MaxSections;
    private const int FirstGroupSize = Limit / 2 + 1;

    [Fact]
    public async Task CreateOverLimitLeavesOriginalWatchesAndCatalogRevisionIntact()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var first = await fixture.Store.CreateSubscriptionAsync(Group(fixture, 0, FirstGroupSize));
        var rejected = Group(fixture, FirstGroupSize, Limit - FirstGroupSize + 1);
        var before = await fixture.Store.ReadWatchPageAsync();

        await Assert.ThrowsAsync<ActiveSectionLimitException>(() => fixture.Store.CreateSubscriptionAsync(rejected));

        Assert.Null(await fixture.Store.FindSubscriptionAsync(rejected.Id));
        Assert.Equal(first.Id, Assert.Single(await fixture.Store.ListSubscriptionsAsync(default)).Id);
        Assert.Equal(before.CurrentCatalogRevision, (await fixture.Store.ReadWatchPageAsync()).CurrentCatalogRevision);
    }

    [Fact]
    public async Task OverlappingGroupsAreAcceptedAtTheExactLimit()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        await fixture.Store.CreateSubscriptionAsync(Group(fixture, 0, FirstGroupSize));
        var overlapping = Group(fixture, FirstGroupSize - 1, Limit - FirstGroupSize + 1);
        var saved = await fixture.Store.CreateSubscriptionAsync(overlapping);
        var watches = await fixture.Store.ListSubscriptionsAsync(default);

        Assert.Equal(2, watches.Length);
        Assert.Equal(Limit, watches.SelectMany(watch => watch.Members).Select(member => member.Key).Distinct().Count());
        Assert.Equal(saved.Id, (await fixture.Store.CreateSubscriptionAsync(overlapping)).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeOverLimitPreservesInactiveWatchAndCatalogRevision(bool expired)
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var now = fixture.Clock.GetUtcNow();
        var expiry = expired ? WatchExpiry.FromLocalDate(new DateOnly(2026, 11, 1)) : null;
        var original = await fixture.Store.CreateSubscriptionAsync(fixture.NewSection(Key(Limit), expiry: expiry));
        if (expiry is not null) fixture.Clock.Set(expiry.ExclusiveUtc);

        var inactive = await fixture.Store.ChangeSubscriptionAsync(expired
            ? new SetSubscriptionExpiry(original.Id, original.DefinitionRevision, fixture.Clock.GetUtcNow(), null)
            : new PauseSubscription(original.Id, original.DefinitionRevision, now));
        Assert.Equal(expired ? WatchStatus.Expired : WatchStatus.Paused, inactive.Status);
        await fixture.Store.CreateSubscriptionAsync(Group(fixture, 0, Limit));
        var before = await fixture.Store.ReadWatchPageAsync();

        await Assert.ThrowsAsync<ActiveSectionLimitException>(() => fixture.Store.ChangeSubscriptionAsync(
            new ResumeSubscription(inactive.Id, inactive.DefinitionRevision, fixture.Clock.GetUtcNow())));

        var stored = (await fixture.Store.FindSubscriptionAsync(inactive.Id))!;
        Assert.Equal(inactive.Status, stored.Status);
        Assert.Equal(inactive.ActivationGeneration, stored.ActivationGeneration);
        Assert.Equal(inactive.DefinitionRevision, stored.DefinitionRevision);
        Assert.Equal(before.CurrentCatalogRevision, (await fixture.Store.ReadWatchPageAsync()).CurrentCatalogRevision);
    }

    [Fact]
    public async Task StoredActiveWatchStopsCountingAtItsExpiryBoundary()
    {
        await using var fixture = await StoreFixture.CreateAsync();
        var expiry = WatchExpiry.FromLocalDate(new DateOnly(2026, 11, 1));
        var original = await fixture.Store.CreateSubscriptionAsync(fixture.NewSection(Key(Limit), expiry: expiry));
        fixture.Clock.Set(expiry.ExclusiveUtc);
        await fixture.Store.CreateSubscriptionAsync(Group(fixture, 0, Limit));

        Assert.Equal(WatchStatus.Active, (await fixture.Store.FindSubscriptionAsync(original.Id))!.Status);
    }

    private static NewSubscription Group(StoreFixture fixture, int start, int count) =>
        new(Guid.NewGuid(), "Test group", SubscriptionKind.Group, Enumerable.Range(start, count).Select(Key),
            true, null, fixture.Clock.GetUtcNow());

    private static SectionKey Key(int index) => StoreFixture.Key((index % 1000).ToString("D3", CultureInfo.InvariantCulture),
        "TEST." + (index / 1000).ToString(CultureInfo.InvariantCulture));
}
