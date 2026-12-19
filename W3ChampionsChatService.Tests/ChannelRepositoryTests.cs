using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using W3ChampionsChatService.Channels;
using W3ChampionsChatService.Domain;

namespace W3ChampionsChatService.Tests;

public class ChannelRepositoryTests : IntegrationTestBase
{
    [Test]
    public async Task Channel_RoundTrips_WithEnumsAsStrings()
    {
        var repo = new ChannelRepository(MongoClient);
        var channel = new ChatChannel
        {
            Type = ChannelType.Dm,
            PairKey = DmPairKey.For("Peter#123", "Wolf#456"),
            RequestState = DmRequestState.Pending,
            LastSeq = 0,
        };

        await repo.Insert(channel);
        var loaded = await repo.Load(channel.Id);

        Assert.AreEqual(ChannelType.Dm, loaded.Type);
        Assert.AreEqual("peter#123|wolf#456", loaded.PairKey);
        Assert.AreEqual(DmRequestState.Pending, loaded.RequestState);
        Assert.IsNull(loaded.ExpiresAt);

        // enum stored as readable string, and stored in the spec-named collection
        var raw = await MongoClient.GetDatabase(MongoDbRepositoryBase.DatabaseName)
            .GetCollection<BsonDocument>(ChatCollections.Channels)
            .Find(new BsonDocument("_id", channel.Id)).FirstAsync();
        Assert.AreEqual("Dm", raw["Type"].AsString);
        Assert.IsFalse(raw.Contains("ExpiresAt"), "null ExpiresAt must be omitted so TTL never sees it");
    }

    [Test]
    public async Task LoadByNormalizedName_FindsPublicChannel()
    {
        var repo = new ChannelRepository(MongoClient);
        await repo.Insert(new ChatChannel { Type = ChannelType.Public, Name = "W3C Lounge", NormalizedName = "w3c lounge" });

        var loaded = await repo.LoadByNormalizedName(ChannelType.Public, "w3c lounge");

        Assert.IsNotNull(loaded);
        Assert.AreEqual("W3C Lounge", loaded.Name);
    }

    [Test]
    public async Task ChannelIndexes_AreCreated_UniquePairKeyPartial_AndTtl()
    {
        await ChatDomainIndexes.EnsureAllAsync(MongoClient);
        await ChatDomainIndexes.EnsureAllAsync(MongoClient); // idempotent — second run must not throw

        var db = MongoClient.GetDatabase(MongoDbRepositoryBase.DatabaseName);
        var indexes = await (await db.GetCollection<ChatChannel>(ChatCollections.Channels).Indexes.ListAsync()).ToListAsync();

        var pairKey = indexes.Single(i => i["name"] == "ux_pairKey_dm");
        Assert.IsTrue(pairKey["unique"].AsBoolean);
        Assert.AreEqual("Dm", pairKey["partialFilterExpression"]["Type"].AsString);

        var ttl = indexes.Single(i => i["name"] == "ttl_expiresAt");
        Assert.AreEqual(0, ttl["expireAfterSeconds"].ToDouble());
        Assert.AreEqual(1, ttl["key"]["ExpiresAt"].ToInt32());
    }

    [Test]
    public async Task DuplicateDmPairKey_IsRejected_ButNonDmChannelsIgnoreTheIndex()
    {
        await ChatDomainIndexes.EnsureAllAsync(MongoClient);
        var repo = new ChannelRepository(MongoClient);
        var pairKey = DmPairKey.For("Peter#123", "Wolf#456");

        await repo.Insert(new ChatChannel { Type = ChannelType.Dm, PairKey = pairKey });
        await Assert.ThrowsAsync<MongoWriteException>(
            () => repo.Insert(new ChatChannel { Type = ChannelType.Dm, PairKey = pairKey }));

        // two public channels without PairKey are fine (partial index only covers Type == Dm)
        await repo.Insert(new ChatChannel { Type = ChannelType.Public, Name = "A", NormalizedName = "a" });
        await repo.Insert(new ChatChannel { Type = ChannelType.Public, Name = "B", NormalizedName = "b" });
    }

    [Test]
    public async Task AllocateSeq_ReturnsSequentialValues()
    {
        var repo = new ChannelRepository(MongoClient);
        var channel = new ChatChannel { Type = ChannelType.Public, Name = "Seq", NormalizedName = "seq" };
        await repo.Insert(channel);

        Assert.AreEqual(1L, await repo.AllocateSeq(channel.Id, DateTime.UtcNow));
        Assert.AreEqual(2L, await repo.AllocateSeq(channel.Id, DateTime.UtcNow));
        Assert.AreEqual(3L, await repo.AllocateSeq(channel.Id, DateTime.UtcNow));
    }

    [Test]
    public async Task AllocateSeq_IsStrictlyMonotonic_UnderConcurrentAllocation()
    {
        var repo = new ChannelRepository(MongoClient);
        var channel = new ChatChannel { Type = ChannelType.Public, Name = "Seq", NormalizedName = "seq" };
        await repo.Insert(channel);

        var tasks = Enumerable.Range(0, 100).Select(_ => Task.Run(() => repo.AllocateSeq(channel.Id, DateTime.UtcNow)));
        var seqs = await Task.WhenAll(tasks);

        // 100 parallel allocations: no duplicates, no gaps, counter lands on exactly 100
        CollectionAssert.AreEquivalent(Enumerable.Range(1, 100).Select(i => (long)i).ToList(), seqs);
        Assert.AreEqual(100L, (await repo.Load(channel.Id)).LastSeq);
    }

    [Test]
    public async Task AllocateSeq_UnknownChannel_Throws()
    {
        var repo = new ChannelRepository(MongoClient);
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.AllocateSeq("does-not-exist", DateTime.UtcNow));
    }

    [Test]
    public async Task AllocateSeq_AlsoStampsLastMessageAt()
    {
        var repo = new ChannelRepository(MongoClient);
        var channel = new ChatChannel { Type = ChannelType.Public, Name = "Seq", NormalizedName = "seq" };
        await repo.Insert(channel);
        Assert.IsNull(channel.LastMessageAt);

        var t1 = new DateTime(2026, 7, 3, 12, 0, 0, DateTimeKind.Utc);
        await repo.AllocateSeq(channel.Id, t1);
        var afterFirst = await repo.Load(channel.Id);
        Assert.IsTrue((afterFirst.LastMessageAt.Value - t1).Duration() < TimeSpan.FromSeconds(1));

        var t2 = t1.AddMinutes(5);
        await repo.AllocateSeq(channel.Id, t2);
        var afterSecond = await repo.Load(channel.Id);
        Assert.IsTrue((afterSecond.LastMessageAt.Value - t2).Duration() < TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task FindOrCreateSemiPublic_CreatesOnFirstJoin_ReturnsExistingAfter()
    {
        await ChatDomainIndexes.EnsureAllAsync(MongoClient);
        var repo = new ChannelRepository(MongoClient);
        var now = DateTime.UtcNow;

        var created = await repo.FindOrCreateSemiPublic("Clan War Room", now);

        Assert.AreEqual(ChannelType.SemiPublic, created.Type);
        Assert.AreEqual("clan war room", created.NormalizedName);
        Assert.AreEqual("Clan War Room", created.Name);
        Assert.AreEqual(0L, created.LastSeq);
        Assert.IsTrue((created.LastMessageAt.Value - now).Duration() < TimeSpan.FromSeconds(1));

        var again = await repo.FindOrCreateSemiPublic("clan war room", now.AddMinutes(1)); // different case/time

        Assert.AreEqual(created.Id, again.Id, "second call must return the SAME channel, not create a new one");
        var all = await repo.LoadAllOfType(ChannelType.SemiPublic);
        Assert.AreEqual(1, all.Count);
    }

    [Test]
    public async Task FindOrCreateSemiPublic_ConcurrentCalls_YieldOneChannel()
    {
        await ChatDomainIndexes.EnsureAllAsync(MongoClient);
        var repo = new ChannelRepository(MongoClient);
        var now = DateTime.UtcNow;

        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() => repo.FindOrCreateSemiPublic("Race Room", now)));
        var results = await Task.WhenAll(tasks);

        var distinctIds = results.Select(c => c.Id).Distinct().ToList();
        Assert.AreEqual(1, distinctIds.Count, "all 8 concurrent find-or-creates must resolve to exactly one channel");

        var all = await repo.LoadAllOfType(ChannelType.SemiPublic);
        Assert.AreEqual(1, all.Count);
    }

    [Test]
    public async Task Channels_UniqueIndex_TypeNormalizedName_ForNameJoinableTypes()
    {
        await ChatDomainIndexes.EnsureAllAsync(MongoClient);
        await ChatDomainIndexes.EnsureAllAsync(MongoClient); // idempotent — second run must not throw

        var db = MongoClient.GetDatabase(MongoDbRepositoryBase.DatabaseName);
        var indexes = await (await db.GetCollection<ChatChannel>(ChatCollections.Channels).Indexes.ListAsync()).ToListAsync();
        var index = indexes.Single(i => i["name"] == "ux_type_normalizedName");
        Assert.IsTrue(index["unique"].AsBoolean);
        Assert.AreEqual(1, index["key"]["Type"].ToInt32());
        Assert.AreEqual(1, index["key"]["NormalizedName"].ToInt32());

        var repo = new ChannelRepository(MongoClient);

        await repo.Insert(new ChatChannel { Type = ChannelType.Public, Name = "Dup", NormalizedName = "dup" });
        await Assert.ThrowsAsync<MongoWriteException>(
            () => repo.Insert(new ChatChannel { Type = ChannelType.Public, Name = "Dup2", NormalizedName = "dup" }));

        await repo.Insert(new ChatChannel { Type = ChannelType.SemiPublic, Name = "SemiDup", NormalizedName = "semidup" });
        await Assert.ThrowsAsync<MongoWriteException>(
            () => repo.Insert(new ChatChannel { Type = ChannelType.SemiPublic, Name = "SemiDup2", NormalizedName = "semidup" }));

        // same normalized name across DIFFERENT name-joinable types is fine — compound key
        await repo.Insert(new ChatChannel { Type = ChannelType.Public, Name = "cross", NormalizedName = "cross" });
        await repo.Insert(new ChatChannel { Type = ChannelType.SemiPublic, Name = "cross", NormalizedName = "cross" });

        // non-name-joinable types are excluded by the partial filter — proves the partial
        // filter (not the base field) drives uniqueness (System channels don't set
        // NormalizedName in practice; this exercises the filter boundary directly)
        await repo.Insert(new ChatChannel { Type = ChannelType.System, SystemKind = SystemChannelKind.Match, SystemRef = "m1", NormalizedName = "dup" });
        await repo.Insert(new ChatChannel { Type = ChannelType.System, SystemKind = SystemChannelKind.Match, SystemRef = "m2", NormalizedName = "dup" });
    }

    [Test]
    public async Task LoadByIds_ReturnsRequestedChannels()
    {
        var repo = new ChannelRepository(MongoClient);
        var a = new ChatChannel { Type = ChannelType.Public, Name = "A", NormalizedName = "a" };
        var b = new ChatChannel { Type = ChannelType.Public, Name = "B", NormalizedName = "b" };
        var c = new ChatChannel { Type = ChannelType.Public, Name = "C", NormalizedName = "c" };
        await repo.Insert(a);
        await repo.Insert(b);
        await repo.Insert(c);

        var loaded = await repo.LoadByIds(new[] { a.Id, c.Id });

        Assert.AreEqual(2, loaded.Count);
        CollectionAssert.AreEquivalent(new[] { a.Id, c.Id }, loaded.Select(x => x.Id).ToList());
    }

    // 2026-08-05 PR36 feedback (Part 3): backs the CountNameJoinableMembershipsForUser rewrite — a
    // server-side count of the Public/SemiPublic subset of a given id set, mirroring exactly what
    // LoadByIds + a client-side type filter used to compute.
    [Test]
    public async Task CountNameJoinableAmongIds_CountsOnlyPublicAndSemiPublic_AmongGivenIds()
    {
        var repo = new ChannelRepository(MongoClient);
        var pub = new ChatChannel { Type = ChannelType.Public, Name = "Pub", NormalizedName = "pub" };
        var semi = new ChatChannel { Type = ChannelType.SemiPublic, Name = "Semi", NormalizedName = "semi" };
        var sys = new ChatChannel { Type = ChannelType.System, SystemKind = SystemChannelKind.Match, SystemRef = "m1" };
        var dm = new ChatChannel { Type = ChannelType.Dm, PairKey = DmPairKey.For("Peter#123", "Wolf#456") };
        var otherPub = new ChatChannel { Type = ChannelType.Public, Name = "Other", NormalizedName = "other" };
        await repo.Insert(pub);
        await repo.Insert(semi);
        await repo.Insert(sys);
        await repo.Insert(dm);
        await repo.Insert(otherPub);

        // otherPub is deliberately excluded from the id set — it must NOT count even though it is
        // name-joinable, proving the filter is (Id ∈ ids) AND (type), not type alone.
        var count = await repo.CountNameJoinableAmongIds(new[] { pub.Id, semi.Id, sys.Id, dm.Id });

        Assert.AreEqual(2, count);
    }

    [Test]
    public async Task CountNameJoinableAmongIds_EmptyIds_ReturnsZero()
    {
        var repo = new ChannelRepository(MongoClient);

        var count = await repo.CountNameJoinableAmongIds(Array.Empty<string>());

        Assert.AreEqual(0, count);
    }

    [Test]
    public async Task LoadAnyByNormalizedName_FindsAcrossTypes()
    {
        var repo = new ChannelRepository(MongoClient);
        await repo.Insert(new ChatChannel { Type = ChannelType.Public, Name = "Public One", NormalizedName = "public one" });
        var semi = new ChatChannel { Type = ChannelType.SemiPublic, Name = "Semi One", NormalizedName = "semi one" };
        await repo.Insert(semi);

        var found = await repo.LoadAnyByNormalizedName("semi one");

        Assert.IsNotNull(found);
        Assert.AreEqual(semi.Id, found.Id);
        Assert.AreEqual(ChannelType.SemiPublic, found.Type);
    }

    // C4 Task 7 review finding: the moderation "scope wall" — {Public, SemiPublic, System+Match} — now
    // exists as TWO independent expressions: ChannelModeration.IsModeratable (a C# predicate, used by
    // ChatHub.DeleteMessage/PurgeMessagesFromUser + the REST message read) and LoadModeratableChannels'
    // Mongo filter (used by the REST channel-listing endpoint), because a C# predicate can't be pushed
    // into a query. They agree today but could silently drift if only one is ever edited, which would
    // let the moderator channel LIST leak clan/lobby/dm channel metadata that the message read still
    // correctly rejects. This test seeds one channel per every ChannelType x SystemChannelKind
    // combination and asserts the two expressions agree EXACTLY on which of them are moderatable, so any
    // future one-sided edit fails the build instead of silently drifting.
    [Test]
    public async Task LoadModeratableChannels_ExactlyMatches_ChannelModerationIsModeratable_AcrossAllTypeKindCombinations()
    {
        var repo = new ChannelRepository(MongoClient);
        var now = DateTime.UtcNow;

        var allChannels = new List<ChatChannel>
        {
            new() { Type = ChannelType.Public, LastMessageAt = now },
            new() { Type = ChannelType.SemiPublic, LastMessageAt = now },
            new() { Type = ChannelType.System, SystemKind = SystemChannelKind.Match, LastMessageAt = now },
            new() { Type = ChannelType.System, SystemKind = SystemChannelKind.Clan, LastMessageAt = now },
            new() { Type = ChannelType.System, SystemKind = SystemChannelKind.Lobby, LastMessageAt = now },
            new() { Type = ChannelType.System, SystemKind = null, LastMessageAt = now },
            new() { Type = ChannelType.Dm, LastMessageAt = now },
            new() { Type = ChannelType.GroupDm, LastMessageAt = now },
        };

        foreach (var channel in allChannels)
        {
            await repo.Insert(channel);
        }

        var expectedIds = allChannels.Where(ChannelModeration.IsModeratable).Select(c => c.Id).ToHashSet();
        var actualIds = (await repo.LoadModeratableChannels(allChannels.Count)).Select(c => c.Id).ToHashSet();

        CollectionAssert.AreEquivalent(expectedIds, actualIds,
            "LoadModeratableChannels' Mongo filter must select EXACTLY the channels ChannelModeration.IsModeratable " +
            "agrees are moderatable — the two scope-wall expressions must never drift apart");
    }

    // ----------------------------------------------------------------------------------------------
    // ChannelLastMessage — the conversation-list projection's compare-and-set write
    // ----------------------------------------------------------------------------------------------

    [Test]
    public async Task TryAdvanceLastMessage_FirstWrite_SetsProjection()
    {
        var repo = new ChannelRepository(MongoClient);
        var channel = new ChatChannel { Type = ChannelType.Dm, RequestState = DmRequestState.Accepted, LastSeq = 0 };
        await repo.Insert(channel);

        var advanced = await repo.TryAdvanceLastMessage(channel.Id, NewProjection(seq: 1, "hello"));

        Assert.IsTrue(advanced, "the first projection write must land — a missing field matches the null leg of the filter");
        var loaded = await repo.Load(channel.Id);
        Assert.AreEqual(1L, loaded.LastMessage.Seq);
        Assert.AreEqual("hello", loaded.LastMessage.Excerpt);
        Assert.AreEqual("peter#123", loaded.LastMessage.SenderBattleTag);
    }

    [Test]
    public async Task TryAdvanceLastMessage_LowerSeq_DoesNotRegressProjection()
    {
        var repo = new ChannelRepository(MongoClient);
        var channel = new ChatChannel { Type = ChannelType.Dm, RequestState = DmRequestState.Accepted, LastSeq = 0 };
        await repo.Insert(channel);
        await repo.TryAdvanceLastMessage(channel.Id, NewProjection(seq: 7, "newest"));

        // Concurrent same-channel sends reach this write serialized only by Mongo, so a lower seq can
        // genuinely land after a higher one. It must lose.
        var advanced = await repo.TryAdvanceLastMessage(channel.Id, NewProjection(seq: 6, "older"));

        Assert.IsFalse(advanced, "an out-of-order lower seq must report that it did not advance the projection");
        var loaded = await repo.Load(channel.Id);
        Assert.AreEqual(7L, loaded.LastMessage.Seq, "the projection must never regress to an older message");
        Assert.AreEqual("newest", loaded.LastMessage.Excerpt);
    }

    [Test]
    public async Task TryAdvanceLastMessage_SameSeqTwice_IsIdempotent()
    {
        var repo = new ChannelRepository(MongoClient);
        var channel = new ChatChannel { Type = ChannelType.Dm, RequestState = DmRequestState.Accepted, LastSeq = 0 };
        await repo.Insert(channel);
        await repo.TryAdvanceLastMessage(channel.Id, NewProjection(seq: 3, "first write"));

        // A retried/duplicated fan-out for the SAME message must not rewrite the row (strictly-greater CAS).
        var advanced = await repo.TryAdvanceLastMessage(channel.Id, NewProjection(seq: 3, "second write"));

        Assert.IsFalse(advanced);
        Assert.AreEqual("first write", (await repo.Load(channel.Id)).LastMessage.Excerpt);
    }

    [Test]
    public async Task TryAdvanceLastMessage_PendingDm_IsANoOp_ConsentWall()
    {
        var repo = new ChannelRepository(MongoClient);
        var channel = new ChatChannel { Type = ChannelType.Dm, RequestState = DmRequestState.Pending, LastSeq = 0 };
        await repo.Insert(channel);

        var advanced = await repo.TryAdvanceLastMessage(channel.Id, NewProjection(seq: 1, "hi, do you know me?"));

        Assert.IsFalse(advanced, "a pending Dm is outside the projected scope — the write must simply not match");
        Assert.IsNull((await repo.Load(channel.Id)).LastMessage, "a recipient must not see a stranger's text before accepting");
    }

    [Test]
    public async Task TryAdvanceLastMessage_ReadsConsentFromTheDurableDoc_NotTheCallersSnapshot()
    {
        // The send path decides scope from a channel it loaded BEFORE the write. If a concurrent
        // AcceptRequest commits in that window, the durable doc is what must decide — otherwise the
        // projection is skipped for a conversation that IS accepted, and the row stays stale until the
        // next message. Same channel, same call, opposite outcome purely from the durable state.
        var repo = new ChannelRepository(MongoClient);
        var channel = new ChatChannel { Type = ChannelType.Dm, RequestState = DmRequestState.Pending, LastSeq = 0 };
        await repo.Insert(channel);
        Assert.IsFalse(await repo.TryAdvanceLastMessage(channel.Id, NewProjection(seq: 1, "before consent")));

        await repo.SetRequestAccepted(channel.Id, DateTime.UtcNow);
        var advanced = await repo.TryAdvanceLastMessage(channel.Id, NewProjection(seq: 2, "after consent"));

        Assert.IsTrue(advanced, "once the durable doc says Accepted the very same write must land");
        Assert.AreEqual("after consent", (await repo.Load(channel.Id)).LastMessage.Excerpt);
    }

    [Test]
    public async Task TryAdvanceLastMessage_GroupDm_AdvancesWithoutAnyRequestState()
    {
        // A group has no consent machine at all — RequestState is null on the doc, so the accepted leg of
        // the filter can never match it and the type leg is what admits it.
        var repo = new ChannelRepository(MongoClient);
        var group = new ChatChannel { Type = ChannelType.GroupDm, Name = "squad", LastSeq = 0 };
        await repo.Insert(group);

        var advanced = await repo.TryAdvanceLastMessage(group.Id, NewProjection(seq: 1, "all tinkers in one place"));

        Assert.IsTrue(advanced);
        Assert.AreEqual("all tinkers in one place", (await repo.Load(group.Id)).LastMessage.Excerpt);
    }

    [Test]
    public async Task LastMessage_RoundTripsAndIsOmittedWhenAbsent()
    {
        var repo = new ChannelRepository(MongoClient);
        // Accepted: this test is about SERIALIZATION, and a pending Dm is outside the projected scope
        // entirely (TryAdvanceLastMessage_PendingDm_IsANoOp_ConsentWall covers that), so it would have
        // nothing to round-trip.
        var without = new ChatChannel { Type = ChannelType.Dm, RequestState = DmRequestState.Accepted, LastSeq = 0 };
        await repo.Insert(without);

        var raw = await MongoClient.GetDatabase(MongoDbRepositoryBase.DatabaseName)
            .GetCollection<BsonDocument>(ChatCollections.Channels)
            .Find(new BsonDocument("_id", without.Id)).FirstAsync();
        Assert.IsFalse(raw.Contains("LastMessage"), "a channel with no projection must omit the field entirely, not store a null");

        var sentAt = new DateTime(2026, 8, 9, 22, 47, 0, DateTimeKind.Utc);
        await repo.TryAdvanceLastMessage(without.Id, new ChannelLastMessage
        {
            Seq = 4,
            SenderBattleTag = "peter#123",
            SenderName = "peter",
            Excerpt = "round trip",
            SentAt = sentAt,
        });

        var loaded = await repo.Load(without.Id);
        Assert.AreEqual(4L, loaded.LastMessage.Seq);
        Assert.AreEqual("peter", loaded.LastMessage.SenderName);
        Assert.AreEqual(sentAt, loaded.LastMessage.SentAt, "SentAt must survive the Mongo round trip as the same UTC instant");
    }

    private static ChannelLastMessage NewProjection(long seq, string excerpt) => new()
    {
        Seq = seq,
        SenderBattleTag = "peter#123",
        SenderName = "peter",
        Excerpt = excerpt,
        SentAt = new DateTime(2026, 8, 9, 22, 0, 0, DateTimeKind.Utc),
    };
}
