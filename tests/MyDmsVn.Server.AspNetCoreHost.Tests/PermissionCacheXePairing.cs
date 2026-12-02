using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Test-only interpretation of retained SQL Server XE events. The SQL workload
// and replay regression tests share this oracle; runtime cache code is unchanged.
internal static class PermissionCacheXePairing
{
    internal static IReadOnlyList<(XElement Acquired, XElement Released)> PairExclusiveMarkerLocks(
        IEnumerable<XElement> events, int databaseId, int markerObjectId,
        IReadOnlySet<long> markerHobts, int writerSessionId, string writerApp)
    {
        string Field(XElement e, string kind, string name, string element = "value") =>
            e.Elements(kind).Single(x => (string?)x.Attribute("name") == name).Element(element)!.Value;
        string Data(XElement e, string name) => Field(e, "data", name);
        long Number(XElement e, string name) => long.Parse(Data(e, name), CultureInfo.InvariantCulture);
        long Sequence(XElement e) => long.Parse(Field(e, "action", "event_sequence"), CultureInfo.InvariantCulture);
        DateTimeOffset Time(XElement e) => DateTimeOffset.Parse((string)e.Attribute("timestamp")!, CultureInfo.InvariantCulture);

        bool IsMarker(XElement e)
        {
            // On the observed SQL2022 engine object_id is populated only for
            // OBJECT locks. The marker's KEY X lock has object_id=0 and its
            // associated_object_id is the HoBT from sys.partitions. Do not parse
            // unrelated METADATA IDs as Int64: their uint64 values may exceed it.
            var resource = Field(e, "data", "resource_type", "text");
            return resource == "OBJECT" ? Number(e, "object_id") == markerObjectId :
                (resource is "KEY" or "PAGE" or "RID" or "HOBT") &&
                markerHobts.Contains(Number(e, "associated_object_id"));
        }

        var selected = events.Where(e => (string?)e.Attribute("name") is "lock_acquired" or "lock_released")
            .Where(e => Number(e, "database_id") == databaseId &&
                Field(e, "action", "client_app_name") == writerApp &&
                int.Parse(Field(e, "action", "session_id"), CultureInfo.InvariantCulture) == writerSessionId)
            .Where(e => Field(e, "data", "mode", "text") is "X" or "Exclusive")
            .Where(IsMarker).OrderBy(Sequence).ToArray();
        Assert.Equal(selected.Length, selected.Select(Sequence).Distinct().Count());

        var acquired = new Dictionary<string, Queue<XElement>>();
        var pairs = new List<(XElement Acquired, XElement Released)>();
        foreach (var e in selected)
        {
            // U-to-X conversion can emit an NL release before the real X
            // release. Match only X, including ownership and the complete
            // resource identity, and use event_sequence to resolve equal times.
            var key = string.Join("|", Data(e, "transaction_id"), Data(e, "database_id"),
                Field(e, "action", "session_id"), Data(e, "resource_type"), Data(e, "associated_object_id"),
                Data(e, "object_id"), Data(e, "resource_0"), Data(e, "resource_1"), Data(e, "resource_2"),
                Data(e, "mode"), Data(e, "owner_type"), Data(e, "lockspace_workspace_id"),
                Data(e, "lockspace_sub_id"), Data(e, "lockspace_nest_id"));
            if ((string?)e.Attribute("name") == "lock_acquired")
            {
                if (!acquired.TryGetValue(key, out var queue))
                    acquired.Add(key, queue = new Queue<XElement>());
                queue.Enqueue(e);
            }
            else
            {
                Assert.True(acquired.TryGetValue(key, out var queue) && queue.Count > 0,
                    "Unpaired exclusive marker lock release.");
                var start = queue!.Dequeue();
                Assert.True(Time(e) >= Time(start), "Exclusive marker lock release precedes acquisition.");
                pairs.Add((start, e));
            }
        }
        Assert.All(acquired.Values, queue => Assert.Empty(queue));
        Assert.NotEmpty(pairs);
        return pairs;
    }
}
