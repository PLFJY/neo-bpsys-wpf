using System.Text.Json.Nodes;
using System.Threading.Channels;

internal sealed partial class SceneState
{
    // Resource readiness is telemetry. Only the C# authority chooses the animation start time.
    private sealed class EntranceBarrier
    {
        internal readonly HashSet<int> Slots = [];
        internal readonly Dictionary<Channel<string>, HashSet<int>> Waiting = [];
        internal bool Sent;
    }
    private readonly Dictionary<string, EntranceBarrier> _entranceBarriers = new(StringComparer.Ordinal);

    private void SynchronizeEntranceBarriers()
    {
        var pending = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        if (_snapshot?["characters"] is JsonArray characters)
            foreach (var character in characters.OfType<JsonObject>())
                if (character["model"] != null && character["entrance"] is JsonObject entrance &&
                    entrance["startedAt"]?.GetValue<long>() == 0 && entrance["eventId"]?.GetValue<string>() is { Length: 32 } id)
                {
                    if (!pending.TryGetValue(id, out var slots)) pending[id] = slots = [];
                    slots.Add(character["slot"]!.GetValue<int>());
                }
        foreach (var id in _entranceBarriers.Keys.Except(pending.Keys).ToArray()) _entranceBarriers.Remove(id);
        foreach (var (id, slots) in pending)
        {
            if (_entranceBarriers.TryGetValue(id, out var existing))
            {
                if (existing.Sent) continue;
                var added = slots.Except(existing.Slots).ToArray();
                foreach (var waiting in existing.Waiting.Values) { waiting.IntersectWith(slots); waiting.UnionWith(added); }
                existing.Slots.Clear(); existing.Slots.UnionWith(slots);
                continue;
            }
            var barrier = new EntranceBarrier(); barrier.Slots.UnionWith(slots);
            foreach (var client in _clients) barrier.Waiting[client] = new(slots);
            _entranceBarriers[id] = barrier;
        }
    }
    private void JoinEntranceBarriers(Channel<string> client)
    {
        foreach (var barrier in _entranceBarriers.Values.Where(barrier => !barrier.Sent))
            barrier.Waiting[client] = new(barrier.Slots);
    }
    private List<string> ReportModelReady(Channel<string> client, JsonObject command)
    {
        if (command["eventId"]?.GetValue<string>() is not { Length: 32 } id ||
            command["slot"]?.GetValue<int>() is not (>= 0 and <= 4) ||
            !_entranceBarriers.TryGetValue(id, out var barrier) || !barrier.Waiting.TryGetValue(client, out var waiting)) return [];
        waiting.Remove(command["slot"]!.GetValue<int>());
        return CollectReadyEntrances();
    }
    private List<string> LeaveEntranceBarriers(Channel<string> client)
    {
        foreach (var barrier in _entranceBarriers.Values) barrier.Waiting.Remove(client);
        return CollectReadyEntrances();
    }
    private List<string> CollectReadyEntrances()
    {
        var ready = new List<string>();
        foreach (var (id, barrier) in _entranceBarriers)
            if (!barrier.Sent && barrier.Waiting.Count > 0 && barrier.Waiting.Values.All(slots => slots.Count == 0))
            { barrier.Sent = true; ready.Add(id); }
        return ready;
    }
    private async Task QueueEntranceReadyAsync(long generation, string id, CancellationToken token)
    {
        if (!IsCurrentSession(generation)) return;
        await Commands.Writer.WriteAsync((generation, new JsonObject { ["type"] = "entranceReady", ["eventId"] = id }.ToJsonString()), token);
    }
}
