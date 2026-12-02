using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Xunit;
using Xunit.Sdk;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

public sealed class PermissionCacheXePairingTests
{
    private const int DatabaseId = 11;
    private const int MarkerObjectId = 62623266;
    private const long MarkerHobt = 72057594050052096;
    private const int WriterSessionId = 58;
    private const string WriterApp = "cache01c_871a7d5e905e44fa8148c4953e6d664e_writer";

    private static XElement[] CapturedEvents()
    {
        using var stream = typeof(PermissionCacheXePairingTests).Assembly.GetManifestResourceStream(
            "PermissionCache.XeMarkerLocks.xml");
        Assert.NotNull(stream);
        return XDocument.Load(stream!).Root!.Elements("event").ToArray();
    }

    private static XElement Field(XElement e, string kind, string name, string element = "value") =>
        e.Elements(kind).Single(x => (string?)x.Attribute("name") == name).Element(element)!;

    private static long Sequence(XElement e) =>
        long.Parse(Field(e, "action", "event_sequence").Value, CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(XElement e) =>
        DateTimeOffset.Parse((string)e.Attribute("timestamp")!, CultureInfo.InvariantCulture);

    private static XElement[] MarkerPair() => CapturedEvents().Where(e => Sequence(e) is 129 or 132).ToArray();

    private static IReadOnlyList<(XElement Acquired, XElement Released)> Pair(IEnumerable<XElement> events) =>
        PermissionCacheXePairing.PairExclusiveMarkerLocks(events, DatabaseId, MarkerObjectId,
            new HashSet<long> { MarkerHobt }, WriterSessionId, WriterApp);

    [Fact]
    public void Captured_key_lock_pairs_by_hobt_with_original_54ms_duration()
    {
        // The unmodified capture includes OBJECT IX, KEY U/NL conversion events,
        // an unrelated KEY X pair, and METADATA X with an unsigned 64-bit ID.
        var pair = Assert.Single(Pair(CapturedEvents()));
        Assert.Equal(129L, Sequence(pair.Acquired));
        Assert.Equal(132L, Sequence(pair.Released));
        Assert.Equal("0", Field(pair.Acquired, "data", "object_id").Value);
        Assert.Equal("72057594050052096", Field(pair.Acquired, "data", "associated_object_id").Value);
        Assert.Equal(TimeSpan.FromMilliseconds(54), Time(pair.Released) - Time(pair.Acquired));
    }

    [Theory]
    [InlineData(129)]
    [InlineData(132)]
    public void Missing_marker_acquire_or_release_is_rejected(int removedSequence)
    {
        var events = CapturedEvents().Where(e => Sequence(e) != removedSequence);
        Assert.ThrowsAny<XunitException>(() => Pair(events));
    }

    [Fact]
    public void Original_object_id_filter_retains_only_intent_locks_and_cannot_pass()
    {
        // Apply the old predicate to the diagnostic records, whose action fields
        // are complete. Failure must reflect missing X locks, not missing actions.
        var filtered = CapturedEvents().Where(e => Field(e, "data", "object_id").Value == "62623266").ToArray();
        Assert.Equal(new long[] { 125, 134 }, filtered.Select(Sequence));
        Assert.ThrowsAny<XunitException>(() => Pair(filtered));
    }

    [Theory]
    [InlineData(90, 91)]
    [InlineData(112, 135)]
    public void Unrelated_metadata_or_user_permission_exclusive_locks_cannot_supply_marker_evidence(int acquire, int release)
    {
        // Event 91 retains associated_object_id=18446181123756392448 (> Int64).
        // Expect an assertion for no marker pairs, never an OverflowException.
        var unrelated = CapturedEvents().Where(e => Sequence(e) == acquire || Sequence(e) == release);
        Assert.ThrowsAny<XunitException>(() => Pair(unrelated));
    }

    [Theory]
    [InlineData("data", "database_id", "12")]
    [InlineData("action", "session_id", "59")]
    [InlineData("action", "client_app_name", "different-writer")]
    [InlineData("data", "associated_object_id", "72057594046513152")]
    public void A_pair_from_another_database_writer_or_hobt_is_rejected(string kind, string name, string value)
    {
        var events = MarkerPair();
        foreach (var e in events) Field(e, kind, name).Value = value;
        Assert.ThrowsAny<XunitException>(() => Pair(events));
    }

    [Theory]
    [InlineData("transaction_id", "8616331")]
    [InlineData("resource_0", "186")]
    [InlineData("resource_1", "130875649")]
    [InlineData("resource_2", "1735361388")]
    [InlineData("owner_type", "4")]
    [InlineData("lockspace_workspace_id", "0x0000000e261ed8a1")]
    [InlineData("lockspace_sub_id", "2")]
    [InlineData("lockspace_nest_id", "2")]
    public void Release_with_a_different_transaction_resource_or_owner_is_not_paired(string name, string value)
    {
        var events = MarkerPair();
        Field(events.Single(e => Sequence(e) == 132), "data", name).Value = value;
        Assert.ThrowsAny<XunitException>(() => Pair(events));
    }

    [Fact]
    public void Equal_timestamps_and_reverse_input_order_are_resolved_by_event_sequence()
    {
        var events = MarkerPair();
        var acquire = events.Single(e => Sequence(e) == 129);
        var release = events.Single(e => Sequence(e) == 132);
        // Synthetic precision boundary: mutate a fresh copy, never the fixture.
        release.SetAttributeValue("timestamp", acquire.Attribute("timestamp")!.Value);
        var pair = Assert.Single(Pair(new[] { release, acquire }));
        Assert.Equal(129L, Sequence(pair.Acquired));
        Assert.Equal(132L, Sequence(pair.Released));
        Assert.Equal(TimeSpan.Zero, Time(pair.Released) - Time(pair.Acquired));
    }

    [Fact]
    public void Duplicate_marker_event_sequence_is_rejected()
    {
        var events = MarkerPair();
        var duplicate = new XElement(events.Single(e => Sequence(e) == 129));
        Assert.ThrowsAny<XunitException>(() => Pair(events.Append(duplicate)));
    }

    [Fact]
    public void Release_timestamp_before_acquisition_is_rejected()
    {
        var events = MarkerPair();
        events.Single(e => Sequence(e) == 132).SetAttributeValue("timestamp", "2026-12-02T03:46:43.803Z");
        Assert.ThrowsAny<XunitException>(() => Pair(events));
    }
}
